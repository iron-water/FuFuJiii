using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Android.OS;
using Android.Systems;
using Java.Lang;
using FuFuJiii.Core.Sandbox;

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
        var manifest = RuntimeManifest.Parse(text);
        if (manifest.SchemaVersion != 2) throw new SandboxException("invalid_runtime_manifest");
        if ((int)Build.VERSION.SdkInt < manifest.MinSdk) throw new SandboxException("unsupported_sdk");
        return manifest;
    }

    public string? FindInstalledRootfs(RuntimeManifest manifest)
    {
        var installed = RuntimePublication.Find(_runtimeDir, manifest);
        if (installed is not null) VerifyBinaries(manifest);
        return installed;
    }

    // The legacy interface entry point has no probe callback. Never publish an untested rootfs.
    string ISandboxRuntimeInstaller.Install(RuntimeManifest manifest) => throw new SandboxException("runtime_probe_required");

    public string InstallVerified(RuntimeManifest manifest, Action<string> verify, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (manifest.SchemaVersion != 2 || manifest.ComputeFingerprint() != LoadManifest().ComputeFingerprint())
            throw new SandboxException("invalid_runtime_manifest");
        VerifyBinaries(manifest);
        return RuntimePublication.InstallVerified(_runtimeDir, manifest, CheckStorage, Populate, verify, cancellationToken);

        void CheckStorage()
        {
            using var stat = new StatFs(_runtimeDir);
            if (stat.AvailableBytes < manifest.RequiredFreeBytes(stat.BlockSizeLong))
                throw new SandboxException("insufficient_storage");
        }

        void Populate(string root)
        {
            using var downloader = new RuntimeLayerDownloader();
            var extractor = new TarSafeExtractor(
                chmod: static (path, mode) => Os.Chmod(path, mode & 0x1ff),
                createSymlink: static (linkPath, target) => Os.Symlink(target, linkPath),
                createHardlink: static (linkPath, existingPath) => Os.Link(existingPath, linkPath));
            var scratch = Path.Combine(Path.GetDirectoryName(root)!, "layer.tgz");
            foreach (var layer in manifest.Archives)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var file = new FileStream(scratch, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    65536, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                downloader.DownloadAsync(layer, file, cancellationToken).GetAwaiter().GetResult();
                using var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
                try { extractor.Extract(gzip, layer.MaxBytes, root, layer.MaxEntries, cancellationToken, debianLayer: true); }
                catch (InvalidDataException) { throw new SandboxException("archive_invalid_entry"); }
            }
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

        VerifyLauncher();
    }

    public string VerifyLauncher()
    {
        var launcher = Path.Combine(_nativeDir, "libfufujiii_sandbox_exec.so");
        if (!File.Exists(launcher)) throw new SandboxException("missing_launcher");
        using var stream = _context.Assets!.Open("sandbox/launcher.sha256");
        var bytes = new byte[128];
        var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var expected = Encoding.ASCII.GetString(bytes, 0, count).Trim();
        using var binary = File.OpenRead(launcher);
        if (count == bytes.Length || expected.Length != 64 ||
            !string.Equals(expected, ComputeSha256(binary, MaxCompressedBytes), StringComparison.OrdinalIgnoreCase))
            throw new SandboxException("launcher_hash_mismatch");
        return launcher;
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
}

internal sealed class AndroidSandboxProcessRunner(string nativeDir, string temporaryDir, AndroidRuntimeInstaller installer) : ISandboxProcessRunner
{
    public ISandboxProcessHandle Start(SandboxLaunchSpec spec)
    {
        var launcher = installer.VerifyLauncher();
        var taskDir = RuntimePublication.CreateTaskDirectory(temporaryDir);
        try
        {
            return StartProcess(spec, launcher, taskDir);
        }
        catch
        {
            if (Directory.Exists(taskDir)) RuntimePublication.DeleteScratch(taskDir);
            throw;
        }
    }

    private ISandboxProcessHandle StartProcess(SandboxLaunchSpec spec, string launcher, string taskDir)
    {
        // Keep guest /tmp separate from PRoot's own loader scratch files.
        var guestTmp = Directory.CreateDirectory(Path.Combine(taskDir, "tmp")).FullName;
        var command = new List<string>
        {
            launcher,
            (spec.TimeoutMs + 1000).ToString(),
            Path.Combine(nativeDir, "libproot.so"),
            "--kill-on-exit",
            "-r", spec.RootfsPath,
            "-b", "/dev/null", "-b", "/dev/zero", "-b", "/dev/random", "-b", "/dev/urandom",
            "-b", $"{guestTmp}:/tmp",
            "-b", $"{spec.WorkspacePath}:/workspace",
            "-w", spec.Cwd == "." ? "/workspace" : $"/workspace/{spec.Cwd}",
        };
        command.AddRange(spec.Argv);

        var builder = new ProcessBuilder(command)!
            .Directory(new Java.IO.File(taskDir))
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
        env["PROOT_TMP_DIR"] = taskDir;

        var process = builder.Start() ?? throw new SandboxException("spawn_failed");
        return new AndroidSandboxProcessHandle(process, taskDir);
    }
}

internal sealed class AndroidSandboxProcessHandle : ISandboxProcessHandle
{
    private readonly Java.Lang.Process _process;
    private readonly string _taskDir;
    private readonly Task _drainTask;
    private int _cancelled;
    private volatile bool _drainFailed;

    public BoundedOutput Output { get; } = new();

    public AndroidSandboxProcessHandle(Java.Lang.Process process, string taskDir)
    {
        _process = process;
        _taskDir = taskDir;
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
                try { RuntimePublication.DeleteScratch(_taskDir); }
                catch { _drainFailed = true; }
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
