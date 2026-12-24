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

public sealed record RuntimeArchive(string Asset, string Sha256, long MaxBytes);
public sealed record RuntimeBinary(string Name, string Sha256);

public sealed record RuntimeManifest(
    string Version,
    string Abi,
    int MinSdk,
    IReadOnlyList<RuntimeArchive> Archives,
    IReadOnlyList<RuntimeBinary> Binaries,
    IReadOnlyList<string> Packages)
{
    private static readonly Regex HashRegex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VersionRegex = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BinaryRegex = new("^[A-Za-z0-9._-]{1,128}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> RootKeys =
        ["schemaVersion", "version", "abi", "minSdk", "archives", "binaries", "packages"];
    private static readonly HashSet<string> ArchiveKeys = ["asset", "sha256", "maxBytes"];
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
            RequireKeys(root, RootKeys);
            if (GetIntStrict(root, "schemaVersion") != 1)
                throw new SandboxException("invalid_runtime_manifest");

            var version = GetStringStrict(root, "version");
            if (!VersionRegex.IsMatch(version) || version is "." or "..")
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
                RequireKeys(item, ArchiveKeys);
                var asset = GetStringStrict(item, "asset");
                if (!IsSafeAssetPath(asset))
                    throw new SandboxException("invalid_runtime_manifest");
                var sha = GetStringStrict(item, "sha256");
                if (!HashRegex.IsMatch(sha))
                    throw new SandboxException("invalid_runtime_manifest");
                var maxBytes = GetLongStrict(item, "maxBytes");
                if (maxBytes is < 1 or > MaxArchiveBytes)
                    throw new SandboxException("invalid_runtime_manifest");
                archives.Add(new RuntimeArchive(asset, sha.ToLowerInvariant(), maxBytes));
            }
            if (archives.Count is < 1 or > MaxArchives)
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
            if (binaries.Count is < 2 or > MaxBinaries)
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

            return new RuntimeManifest(version, abi, minSdk, archives, binaries, packages);
        }
    }

    /// <summary>Matches Kotlin RuntimeInstaller.manifestFingerprint length-prefixed SHA-256 exactly.</summary>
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

        Feed(Version);
        Feed(Abi);
        Feed(MinSdk.ToString());
        foreach (var a in Archives)
        {
            Feed(a.Asset);
            Feed(a.Sha256);
            Feed(a.MaxBytes.ToString());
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
            actual.Add(prop.Name);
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
