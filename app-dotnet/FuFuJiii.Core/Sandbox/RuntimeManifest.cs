using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FuFuJiii.Core.Sandbox;

public sealed class SandboxException : Exception
{
    public string Code { get; }
    public SandboxException(string code, string? message = null) : base(message ?? code) => Code = code;
}

public sealed record RuntimeArchive(string Asset, string Sha256, long MaxBytes)
{
    // Only v1 has an APK asset. In v2 the APK pins a digest, never a user-controlled URL.
    public long CompressedBytes { get; init; }
    public int MaxEntries { get; init; } = TarSafeExtractor.MaxEntries;
}
public sealed record RuntimeBinary(string Name, string Sha256);

public sealed record RuntimeManifest(
    string Version,
    string Abi,
    int MinSdk,
    IReadOnlyList<RuntimeArchive> Archives,
    IReadOnlyList<RuntimeBinary> Binaries,
    IReadOnlyList<string> Packages)
{
    public int SchemaVersion { get; init; } = 1;
    public string? ImageSha256 { get; init; }
    private static readonly Regex HashRegex = new(@"^[0-9a-fA-F]{64}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VersionRegex = new(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BinaryRegex = new(@"^[A-Za-z0-9._-]{1,128}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> RootKeys =
        ["schemaVersion", "version", "abi", "minSdk", "archives", "binaries", "packages"];
    private static readonly HashSet<string> DebianKeys = [.. RootKeys, "imageSha256"];
    private static readonly HashSet<string> ArchiveKeys = ["asset", "sha256", "maxBytes"];
    private static readonly HashSet<string> LayerKeys = ["sha256", "compressedBytes", "maxBytes", "maxEntries"];
    private static readonly HashSet<string> Arm64Libraries =
        ["libproot.so", "libproot-loader.so", "libtalloc.so", "libandroid-shmem.so"];
    private static readonly HashSet<string> BinaryKeys = ["name", "sha256"];

    public const int MaxArchives = 4;
    public const int MaxBinaries = 16;
    public const int MaxPackages = 64;
    public const long MaxArchiveBytes = 512L * 1024 * 1024;

    public static RuntimeManifest Parse(string text)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new SandboxException("invalid_runtime_manifest");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new SandboxException("invalid_runtime_manifest");
            var schema = GetIntStrict(root, "schemaVersion");
            if (schema is not (1 or 2))
                throw new SandboxException("invalid_runtime_manifest");
            RequireKeys(root, schema == 1 ? RootKeys : DebianKeys);
            var image = schema == 2 ? GetStringStrict(root, "imageSha256").ToLowerInvariant() : null;
            if (image is not null && !HashRegex.IsMatch(image))
                throw new SandboxException("invalid_runtime_manifest");

            var version = GetStringStrict(root, "version");
            if (!VersionRegex.IsMatch(version) || version is "." or ".." ||
                (schema == 2 && !version.StartsWith("debian-", StringComparison.Ordinal)))
                throw new SandboxException("invalid_runtime_manifest");

            var abi = GetStringStrict(root, "abi");
            if (abi != "arm64-v8a")
                throw new SandboxException("unsupported_abi");

            var minSdk = GetIntStrict(root, "minSdk");
            if (minSdk is < 26 or > 1000)
                throw new SandboxException("invalid_runtime_manifest");

            if (!root.TryGetProperty("archives", out var archivesEl) || archivesEl.ValueKind != JsonValueKind.Array)
                throw new SandboxException("invalid_runtime_manifest");
            var archives = new List<RuntimeArchive>();
            foreach (var item in archivesEl.EnumerateArray())
            {
                RequireKeys(item, schema == 1 ? ArchiveKeys : LayerKeys);
                var asset = schema == 1 ? GetStringStrict(item, "asset") : string.Empty;
                if (schema == 1 && !IsSafeAssetPath(asset))
                    throw new SandboxException("invalid_runtime_manifest");
                var sha = GetStringStrict(item, "sha256");
                if (!HashRegex.IsMatch(sha))
                    throw new SandboxException("invalid_runtime_manifest");
                var maxBytes = GetLongStrict(item, "maxBytes");
                if (maxBytes is < 1 or > MaxArchiveBytes)
                    throw new SandboxException("invalid_runtime_manifest");
                var archive = new RuntimeArchive(asset, sha.ToLowerInvariant(), maxBytes);
                if (schema == 2)
                {
                    var compressed = GetLongStrict(item, "compressedBytes");
                    var entries = GetIntStrict(item, "maxEntries");
                    if (compressed is < 1 or > MaxArchiveBytes || compressed > maxBytes ||
                        entries is < 1 or > TarSafeExtractor.MaxEntries || archives.Any(a => a.Sha256 == archive.Sha256))
                        throw new SandboxException("invalid_runtime_manifest");
                    archive = archive with { CompressedBytes = compressed, MaxEntries = entries };
                }
                archives.Add(archive);
            }
            if (archives.Count is < 1 or > MaxArchives || (schema == 2 &&
                (archives.Count != 3 || archives.Sum(a => a.MaxBytes) > 1024L * 1024 * 1024 ||
                 archives.Sum(a => a.CompressedBytes) > MaxArchiveBytes || archives.Sum(a => a.MaxEntries) > TarSafeExtractor.MaxEntries)))
                throw new SandboxException("invalid_runtime_manifest");

            if (!root.TryGetProperty("binaries", out var binariesEl) || binariesEl.ValueKind != JsonValueKind.Array)
                throw new SandboxException("invalid_runtime_manifest");
            var binaries = new List<RuntimeBinary>();
            var seenBinaries = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in binariesEl.EnumerateArray())
            {
                RequireKeys(item, BinaryKeys);
                var name = GetStringStrict(item, "name");
                if (!BinaryRegex.IsMatch(name) || name is "." or ".." || !seenBinaries.Add(name))
                    throw new SandboxException("invalid_runtime_manifest");
                var sha = GetStringStrict(item, "sha256");
                if (!HashRegex.IsMatch(sha))
                    throw new SandboxException("invalid_runtime_manifest");
                binaries.Add(new RuntimeBinary(name, sha.ToLowerInvariant()));
            }
            if (binaries.Count is < 2 or > MaxBinaries || (schema == 2 && !Arm64Libraries.SetEquals(seenBinaries)))
                throw new SandboxException("invalid_runtime_manifest");

            if (!root.TryGetProperty("packages", out var packagesEl) || packagesEl.ValueKind != JsonValueKind.Array)
                throw new SandboxException("invalid_runtime_manifest");
            var packages = new List<string>();
            foreach (var item in packagesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new SandboxException("invalid_runtime_manifest");
                var value = item.GetString() ?? string.Empty;
                if (value.Length is 0 or > 128 || value.Contains('\0'))
                    throw new SandboxException("invalid_runtime_manifest");
                packages.Add(value);
            }
            if (packages.Count is < 1 or > MaxPackages)
                throw new SandboxException("invalid_runtime_manifest");

            return new RuntimeManifest(version, abi, minSdk, archives, binaries, packages)
            {
                SchemaVersion = schema,
                ImageSha256 = image,
            };
        }
    }

    // Available bytes already exclude retained versions and workspaces. Only one compressed
    // layer coexists with staging. Reserve a block per entry for padding and directory data.
    public long RequiredFreeBytes(long blockSize)
    {
        if (blockSize is < 1 or > 1024 * 1024)
            throw new SandboxException("invalid_storage_geometry");
        return checked(Archives.Sum(a => a.MaxBytes) + Archives.Max(a => a.CompressedBytes)
            + Archives.Sum(a => (long)a.MaxEntries) * blockSize + 32L * 1024 * 1024);
    }

    /// <summary>v1 matches Kotlin RuntimeInstaller.manifestFingerprint exactly.</summary>
    public string ComputeFingerprint()
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var lenBuf = new byte[4];
        void Feed(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            BinaryPrimitives.WriteInt32BigEndian(lenBuf, bytes.Length);
            hasher.AppendData(lenBuf);
            hasher.AppendData(bytes);
        }

        if (SchemaVersion == 2)
        {
            Feed("v2");
            Feed(ImageSha256!);
        }
        Feed(Version);
        Feed(Abi);
        Feed(MinSdk.ToString());
        foreach (var a in Archives)
        {
            Feed(a.Asset);
            Feed(a.Sha256);
            Feed(a.MaxBytes.ToString());
            if (SchemaVersion == 2)
            {
                Feed(a.CompressedBytes.ToString());
                Feed(a.MaxEntries.ToString());
            }
        }
        foreach (var b in Binaries)
        {
            Feed(b.Name);
            Feed(b.Sha256);
        }
        foreach (var p in Packages)
            Feed(p);

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool IsSafeAssetPath(string value)
    {
        if (!value.StartsWith("sandbox/", StringComparison.Ordinal) || value.StartsWith('/') || value.Length > 512)
            return false;
        if (value.Contains('\\') || value.Contains('\0') || value.Contains(':'))
            return false;
        var segments = value.Split('/');
        return segments.Length > 0 && segments.All(static s => s.Length > 0 && s is not ("." or ".."));
    }

    private static void RequireKeys(JsonElement el, HashSet<string> expected)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new SandboxException("invalid_runtime_manifest");
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in el.EnumerateObject())
            if (!actual.Add(prop.Name))
                throw new SandboxException("invalid_runtime_manifest");
        if (!actual.SetEquals(expected))
            throw new SandboxException("invalid_runtime_manifest");
    }

    private static string GetStringStrict(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            throw new SandboxException("invalid_runtime_manifest");
        return prop.GetString() ?? string.Empty;
    }

    private static int GetIntStrict(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var value))
            throw new SandboxException("invalid_runtime_manifest");
        return value;
    }

    private static long GetLongStrict(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out var value))
            throw new SandboxException("invalid_runtime_manifest");
        return value;
    }
}

/// <summary>Anonymous, read-only pulls for the single repository pinned by the signed APK.</summary>
public sealed class RuntimeLayerDownloader(HttpMessageHandler? handler = null) : IDisposable
{
    private const string BlobPath = "/v2/library/buildpack-deps/blobs/sha256:";
    private const string TokenEndpoint = "https://auth.docker.io/token?service=registry.docker.io&scope=repository:library/buildpack-deps:pull";
    private readonly HttpClient _client = new(handler ?? new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public void Dispose() => _client.Dispose();

    public async Task DownloadAsync(RuntimeArchive layer, Stream staging, CancellationToken cancellationToken)
    {
        if (layer.CompressedBytes is < 1 or > RuntimeManifest.MaxArchiveBytes || layer.Sha256.Length != 64 ||
            !layer.Sha256.All(char.IsAsciiHexDigit)) throw new SandboxException("invalid_runtime_manifest");
        // The public mirror can evict old layers. Retry against Docker Hub using only
        // its anonymous pull scope. Never persist the bearer or forward it to a CDN.
        for (var attempt = 0; attempt < 2; ++attempt)
        {
            cancellationToken.ThrowIfCancellationRequested();
            staging.SetLength(0);
            staging.Position = 0;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            try
            {
                using var response = await OpenAsync(layer.Sha256, attempt != 0, timeout.Token).ConfigureAwait(false);
                if (response.Content.Headers.ContentLength is long length && length != layer.CompressedBytes)
                    throw new SandboxException("archive_length_mismatch");
                using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var remaining = layer.CompressedBytes;
                var buffer = new byte[65536];
                while (true)
                {
                    var n = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    if (n > remaining) throw new SandboxException("archive_length_mismatch");
                    remaining -= n;
                    hash.AppendData(buffer, 0, n);
                    try { await staging.WriteAsync(buffer.AsMemory(0, n), timeout.Token).ConfigureAwait(false); }
                    catch (IOException) { throw new SandboxException("runtime_write_failed"); }
                }
                if (remaining != 0) throw new EndOfStreamException();
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(layer.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new SandboxException("archive_hash_mismatch");
                staging.Position = 0;
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt != 0)
                    throw new SandboxException(ex is OperationCanceledException ? "runtime_download_timeout" : "runtime_download_failed");
                await Task.Delay(350, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<HttpResponseMessage> OpenAsync(string digest, bool direct, CancellationToken token)
    {
        var endpoint = direct ? "https://registry-1.docker.io" : "https://mirror.gcr.io";
        var uri = new Uri(endpoint + BlobPath + digest);
        for (var hop = 0; hop <= 3; ++hop)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (direct && hop == 0)
                request.Headers.Authorization = new("Bearer", await AnonymousPullTokenAsync(token).ConfigureAwait(false));
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.OK) return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                    throw new HttpRequestException();
                if (!Uri.TryCreate(uri, location, out var next) || next.Scheme != Uri.UriSchemeHttps ||
                    !next.IsDefaultPort || next.UserInfo.Length != 0 || next.Host is not ("mirror.gcr.io" or
                    "storage.googleapis.com" or "production.cloudflare.docker.com" or "production.cloudfront.docker.com" or
                    "docker-images-prod.6aa30f8b08e16409b46e0173d6de2f56.r2.cloudflarestorage.com"))
                    throw new SandboxException("runtime_redirect_rejected");
                uri = next;
            }
        }
        throw new SandboxException("runtime_redirect_rejected");
    }

    private async Task<string> AnonymousPullTokenAsync(CancellationToken token)
    {
        using var response = await _client.GetAsync(TokenEndpoint, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK) throw new HttpRequestException();
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[16385];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: token).ConfigureAwait(false);
        if (count < bytes.Length)
        {
            try
            {
                using var json = JsonDocument.Parse(bytes.AsMemory(0, count));
                if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("token", out var value) &&
                    value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 8192 } bearer &&
                    bearer.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '~' or '+' or '/' or '=')) return bearer;
            }
            catch (JsonException) { }
        }
        throw new SandboxException("runtime_download_failed");
    }
}

/// <summary>Serial installation is owned by SandboxManagerCore. Status reads never modify disk.</summary>
public static class RuntimePublication
{
    private const string Prefix = ".staging-";
    private const string TaskPrefix = "task-";
    private static readonly HashSet<string> SweptTaskRoots = new(StringComparer.Ordinal);

    public static string? Find(string runtimeDir, RuntimeManifest manifest)
    {
        var destination = Path.Combine(runtimeDir, manifest.Version);
        var marker = Path.Combine(destination, ".complete");
        var root = Path.Combine(destination, "rootfs");
        if (!PlainDirectory(runtimeDir) || !PlainDirectory(destination) || !PlainDirectory(root) ||
            !File.Exists(marker) || (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 ||
            new FileInfo(marker).Length != 64) return null;
        return File.ReadAllText(marker, Encoding.ASCII) == manifest.ComputeFingerprint() ? root : null;
    }

    public static string InstallVerified(string runtimeDir, RuntimeManifest manifest, Action checkStorage,
        Action<string> populate, Action<string> verify, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(runtimeDir);
        if (!PlainDirectory(runtimeDir)) throw new SandboxException("runtime_unsafe_directory");
        // A killed process cannot run finally. Only collect our own unpublished staging names.
        Sweep(runtimeDir, Prefix);
        var destination = Path.Combine(runtimeDir, manifest.Version);
        if (Find(runtimeDir, manifest) is { } installed)
        {
            try
            {
                verify(installed);
                token.ThrowIfCancellationRequested();
                return installed;
            }
            catch (SandboxException ex) when (ex.Code == "runtime_health_failed" && !token.IsCancellationRequested)
            {
                // Preserve the failed tree for diagnosis. A later explicit retry may install a clean copy.
                Directory.Move(destination, Path.Combine(runtimeDir, ".failed-" + Guid.NewGuid().ToString("N")));
                throw;
            }
        }
        // A missing/bad marker is never reused. Keep older releases and same-version data intact.
        if ((Directory.Exists(destination) && !PlainDirectory(destination)) || File.Exists(destination))
            throw new SandboxException("runtime_version_conflict");
        checkStorage();
        var staging = Path.Combine(runtimeDir, Prefix + Guid.NewGuid().ToString("N"));
        try
        {
            var root = Path.Combine(staging, "rootfs");
            Directory.CreateDirectory(root);
            populate(root);
            token.ThrowIfCancellationRequested();
            verify(root);
            using (var marker = new FileStream(Path.Combine(staging, ".complete"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                marker.Write(Encoding.ASCII.GetBytes(manifest.ComputeFingerprint()));
                marker.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(destination))
                Directory.Move(destination, Path.Combine(runtimeDir, ".invalid-" + Guid.NewGuid().ToString("N")));
            Directory.Move(staging, destination);
            return Path.Combine(destination, "rootfs");
        }
        finally
        {
            if (Directory.Exists(staging)) DeleteScratch(staging);
        }
    }

    private static bool PlainDirectory(string path) => Directory.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    // One app-scoped runner owns this cache. Sweep interrupted tasks once per process,
    // before the first launch, so a later concurrent launch cannot delete a live task.
    public static string CreateTaskDirectory(string temporaryDir)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(temporaryDir));
        Directory.CreateDirectory(root);
        if (!PlainDirectory(root)) throw new SandboxException("runtime_unsafe_directory");
        lock (SweptTaskRoots)
        {
            if (!SweptTaskRoots.Contains(root))
            {
                Sweep(root, TaskPrefix);
                SweptTaskRoots.Add(root);
            }
        }
        return Directory.CreateDirectory(Path.Combine(root, TaskPrefix + Guid.NewGuid().ToString("N"))).FullName;
    }

    private static void Sweep(string parent, string prefix)
    {
        foreach (var old in Directory.EnumerateFileSystemEntries(parent, prefix + "*"))
            if (Matches(Path.GetFileName(old), prefix)) DeleteScratch(old);
    }

    private static bool Matches(string name, string prefix) => name.StartsWith(prefix, StringComparison.Ordinal) &&
        name.Length == prefix.Length + 32 && Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);

    public static void DeleteScratch(string path)
    {
        var name = Path.GetFileName(path);
        if (!Matches(name, Prefix) && !Matches(name, TaskPrefix)) throw new SandboxException("runtime_unsafe_directory");
        // Directory.Delete(recursive:true) does not traverse directory symlinks. Check the
        // supplied top-level name too, including dangling symlinks left by a terminated guest.
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.Directory) != 0)
            Directory.Delete(path, recursive: (attrs & FileAttributes.ReparsePoint) == 0);
        else File.Delete(path);
    }
}
