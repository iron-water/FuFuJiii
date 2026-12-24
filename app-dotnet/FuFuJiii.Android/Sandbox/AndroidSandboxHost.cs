using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Android.OS;
using Android.Systems;
using Java.Lang;
using FuFuJiii.Core.Sandbox;
using Exception = System.Exception;

namespace FuFuJiii.Android.Sandbox;

internal sealed class AndroidRuntimeInstaller : ISandboxRuntimeInstaller
{
    private const long MaxCompressedBytes = 512L * 1024 * 1024;
    private readonly Context _context;
    private readonly string _runtimeDir;
    private readonly string _nativeDir;

    public AndroidRuntimeInstaller(Context context, string runtimeDir)
    {
        _context = context.ApplicationContext ?? context;
        _runtimeDir = runtimeDir;
        _nativeDir = _context.ApplicationInfo?.NativeLibraryDir
            ?? throw new SandboxException("missing_native_dir");
    }

    public bool IsDeviceSupported(out string abi, out string? unsupportedReason)
    {
        var abis = Build.SupportedAbis ?? [];
        abi = abis.Count > 0 ? abis[0] : "unknown";
        if ((int)Build.VERSION.SdkInt < 26)
        {
            unsupportedReason = "unsupported_sdk";
            return false;
        }
        if (!abis.Contains("arm64-v8a", StringComparer.Ordinal))
        {
            unsupportedReason = "unsupported_abi";
            return false;
        }
        abi = "arm64-v8a";
        unsupportedReason = null;
        return true;
    }

    public RuntimeManifest LoadManifest()
    {
        using var stream = _context.Assets!.Open("sandbox/runtime.json");
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = stream.Read(buf, 0, buf.Length)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > 65_536)
                throw new SandboxException("invalid_runtime_manifest");
        }
        var text = Encoding.UTF8.GetString(ms.ToArray());
        return RuntimeManifest.Parse(text);
    }

    public string? FindInstalledRootfs(RuntimeManifest manifest)
    {
        var destination = Path.Combine(_runtimeDir, manifest.Version);
        var marker = Path.Combine(destination, ".complete");
        var rootfs = Path.Combine(destination, "rootfs");
        if (!File.Exists(marker) || !Directory.Exists(rootfs))
            return null;
        var info = new FileInfo(marker);
        if (info.Length > 128)
            return null;
        var expected = manifest.ComputeFingerprint();
        var actual = File.ReadAllText(marker, Encoding.ASCII).Trim();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            return null;
        try
        {
            VerifyBinaries(manifest);
            return rootfs;
        }
        catch
        {
            return null;
        }
    }

    public string Install(RuntimeManifest manifest)
    {
        Directory.CreateDirectory(_runtimeDir);
        VerifyBinaries(manifest);

        var fingerprint = manifest.ComputeFingerprint();
        var destination = Path.Combine(_runtimeDir, manifest.Version);
        var marker = Path.Combine(destination, ".complete");
        var rootfs = Path.Combine(destination, "rootfs");
        if (File.Exists(marker) && Directory.Exists(rootfs) &&
            new FileInfo(marker).Length <= 128 &&
            string.Equals(File.ReadAllText(marker, Encoding.ASCII).Trim(), fingerprint, StringComparison.Ordinal))
        {
            return rootfs;
        }

        if (Directory.Exists(destination) || File.Exists(destination))
            throw new SandboxException("runtime_version_conflict");

        long budget = manifest.Archives.Sum(static a => a.MaxBytes);
        if (budget > 1024L * 1024 * 1024)
            throw new SandboxException("runtime_too_large");

        using (var stat = new StatFs(_runtimeDir))
        {
            if (stat.AvailableBytes < budget + 32L * 1024 * 1024)
                throw new SandboxException("insufficient_storage");
        }

        var staging = Path.Combine(_runtimeDir, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var stagingRoot = Path.Combine(staging, "rootfs");
            Directory.CreateDirectory(stagingRoot);

            foreach (var archive in manifest.Archives)
            {
                string actualHash;
                using (var hashStream = _context.Assets!.Open(archive.Asset))
                    actualHash = ComputeSha256(hashStream, MaxCompressedBytes);
                if (!string.Equals(actualHash, archive.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new SandboxException("archive_hash_mismatch");

                using var assetStream = _context.Assets!.Open(archive.Asset);
                using var gzip = new GZipStream(assetStream, CompressionMode.Decompress);
                var extractor = new TarSafeExtractor(
                    chmod: static (path, mode) => Os.Chmod(path, mode & 0x1ff),
                    createSymlink: static (linkPath, target) => Os.Symlink(target, linkPath),
                    createHardlink: static (linkPath, existingPath) => Os.Link(existingPath, linkPath));
                extractor.Extract(gzip, archive.MaxBytes, stagingRoot);
            }

            var stagingMarker = Path.Combine(staging, ".complete");
            using (var fs = new FileStream(stagingMarker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.ASCII.GetBytes(fingerprint);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            Directory.Move(staging, destination);
            return Path.Combine(destination, "rootfs");
        }
        finally
        {
            if (Directory.Exists(staging))
                DeleteTreeNoFollow(staging);
        }
    }

    public void VerifyBinaries(RuntimeManifest manifest)
    {
        var names = manifest.Binaries.Select(static b => b.Name).ToHashSet(StringComparer.Ordinal);
        if (!names.Contains("libproot.so") || !names.Contains("libproot-loader.so"))
            throw new SandboxException("missing_runtime_binary_manifest");

        foreach (var bin in manifest.Binaries)
        {
            var path = Path.Combine(_nativeDir, bin.Name);
            if (!File.Exists(path))
                throw new SandboxException("missing_runtime_binary", $"Missing {bin.Name} in {_nativeDir}");
            using var fs = File.OpenRead(path);
            var actual = ComputeSha256(fs, MaxCompressedBytes);
            if (!string.Equals(actual, bin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new SandboxException("binary_hash_mismatch", $"SHA-256 mismatch for {bin.Name}");
        }

        if (!File.Exists(Path.Combine(_nativeDir, "libfufujiii_sandbox_exec.so")))
            throw new SandboxException("missing_launcher");
    }

    private static string ComputeSha256(Stream stream, long maxBytes)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65_536];
        long total = 0;
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += n;
            if (total > maxBytes)
                throw new SandboxException("asset_too_large");
            hasher.AppendData(buffer, 0, n);
        }
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static void DeleteTreeNoFollow(string path)
    {
        try
        {
            var st = Os.Lstat(path);
            if (st is not null && (st.StMode & OsConstants.SIfmt) == OsConstants.SIfdir)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                    DeleteTreeNoFollow(entry);
                Directory.Delete(path, recursive: false);
            }
            else
            {
                Os.Remove(path);
            }
        }
        catch
        {
        }
    }
}

internal sealed class AndroidSandboxProcessRunner(string nativeDir, string temporaryDir) : ISandboxProcessRunner
{
    public ISandboxProcessHandle Start(SandboxLaunchSpec spec)
    {
        Directory.CreateDirectory(temporaryDir);
        var command = new List<string>
        {
            Path.Combine(nativeDir, "libfufujiii_sandbox_exec.so"),
            (spec.TimeoutMs + 1000).ToString(),
            Path.Combine(nativeDir, "libproot.so"),
            "--kill-on-exit",
            "-r", spec.RootfsPath,
            "-b", $"{spec.WorkspacePath}:/workspace",
            "-w", spec.Cwd == "." ? "/workspace" : $"/workspace/{spec.Cwd}",
        };
        command.AddRange(spec.Argv);

        var builder = new ProcessBuilder(command)!
            .Directory(new Java.IO.File(temporaryDir))
            !.RedirectErrorStream(true)!;
        var env = builder.Environment()!;
        env.Clear();
        env["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
        env["HOME"] = "/root";
        env["TMPDIR"] = "/tmp";
        env["LANG"] = "C.UTF-8";
        env["LC_ALL"] = "C.UTF-8";
        env["TERM"] = "dumb";
        env["LD_LIBRARY_PATH"] = nativeDir;
        env["PROOT_LOADER"] = Path.Combine(nativeDir, "libproot-loader.so");
        env["PROOT_TMP_DIR"] = temporaryDir;

        var process = builder.Start() ?? throw new SandboxException("spawn_failed");
        return new AndroidSandboxProcessHandle(process);
    }
}

internal sealed class AndroidSandboxProcessHandle : ISandboxProcessHandle
{
    private readonly Java.Lang.Process _process;
    private readonly Task _drainTask;
    private int _cancelled;
    private volatile bool _drainFailed;

    public BoundedOutput Output { get; } = new();

    public AndroidSandboxProcessHandle(Java.Lang.Process process)
    {
        _process = process;
        _drainTask = Task.Run(DrainLoop);
    }

    private void DrainLoop()
    {
        var buffer = new byte[8192];
        try
        {
            using var input = _process.InputStream;
            if (input is null) return;
            while (true)
            {
                var n = input.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                Output.Append(buffer, n);
            }
        }
        catch
        {
            _drainFailed = true;
        }
    }

    public Task<(int? ExitCode, bool DrainFailed)> WaitForExitAsync(CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            using var reg = cancellationToken.Register(Cancel);
            int? code = null;
            try
            {
                code = _process.WaitFor();
                var done = await Task.WhenAny(_drainTask, Task.Delay(1500)).ConfigureAwait(false);
                if (done != _drainTask)
                {
                    _drainFailed = true;
                    try { _process.InputStream?.Close(); } catch { }
                    await Task.WhenAny(_drainTask, Task.Delay(500)).ConfigureAwait(false);
                }
            }
            catch
            {
                _drainFailed = true;
            }
            finally
            {
                try { _process.OutputStream?.Close(); } catch { }
            }
            return (code, _drainFailed);
        });

    public void Cancel()
    {
        if (Interlocked.CompareExchange(ref _cancelled, 1, 0) != 0)
            return;
        try
        {
            var os = _process.OutputStream;
            if (os is not null)
            {
                var bytes = Encoding.ASCII.GetBytes("cancel\n");
                os.Write(bytes, 0, bytes.Length);
                os.Flush();
            }
        }
        catch
        {
            try { _process.OutputStream?.Close(); } catch { }
        }
    }
}
