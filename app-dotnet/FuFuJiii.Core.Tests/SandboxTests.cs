using System.Formats.Tar;
using System.Text;
using FuFuJiii.Core.Sandbox;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class SandboxTests
{
    private static string SampleManifestJson => """
        {
          "schemaVersion": 1,
          "version": "alpine-3.23.7-python-3.12.16-r1",
          "abi": "arm64-v8a",
          "minSdk": 26,
          "archives": [
            {
              "asset": "sandbox/alpine-python-aarch64.tgz",
              "sha256": "fef52b581bad1da37720f69ede923ad958c50c61b044e23887fe750fdcdf2e7d",
              "maxBytes": 42762240
            }
          ],
          "binaries": [
            {"name": "libproot.so", "sha256": "aad737c5b546ee7471f133be90ef20f765aa98a303522557ceed3dff76605085"},
            {"name": "libproot-loader.so", "sha256": "1da54355333cca3fb6ee10e3b82a24df24fb230c99241ce83809bf9e240609b5"}
          ],
          "packages": ["python3=3.12.16-r0", "musl=1.2.5-r24"]
        }
        """;

    [Fact]
    public void RuntimeManifest_ParsesStrict_AndComputesDeterministicFingerprint()
    {
        var manifest = RuntimeManifest.Parse(SampleManifestJson);
        Assert.Equal("alpine-3.23.7-python-3.12.16-r1", manifest.Version);
        Assert.Equal(64, manifest.ComputeFingerprint().Length);
        Assert.Equal(manifest.ComputeFingerprint(), RuntimeManifest.Parse(SampleManifestJson).ComputeFingerprint());

        Assert.Throws<SandboxException>(() => RuntimeManifest.Parse(SampleManifestJson.Replace("arm64-v8a", "x86_64")));
        Assert.Throws<SandboxException>(() => RuntimeManifest.Parse("{}"));
    }

    [Fact]
    public void TarSafeExtractor_ExtractsValidArchive_BlocksTraversalAndEscapingSymlink()
    {
        var temp = Path.Combine(Path.GetTempPath(), "fufujiii-tar-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var goodMs = new MemoryStream();
            using (var writer = new TarWriter(goodMs, TarEntryFormat.Ustar, leaveOpen: true))
            {
                var dir = new UstarTarEntry(TarEntryType.Directory, "bin/");
                writer.WriteEntry(dir);
                var file = new UstarTarEntry(TarEntryType.RegularFile, "bin/hello.txt")
                {
                    DataStream = new MemoryStream("hello-fufujiii"u8.ToArray()),
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                };
                writer.WriteEntry(file);
            }
            goodMs.Position = 0;
            var chmods = new List<(string Path, int Mode)>();
            var extractor = new TarSafeExtractor(chmod: (p, m) => chmods.Add((p, m)));
            extractor.Extract(goodMs, 1024 * 1024, Path.Combine(temp, "ok"));
            Assert.Equal("hello-fufujiii", File.ReadAllText(Path.Combine(temp, "ok", "bin", "hello.txt")));
            Assert.NotEmpty(chmods);

            Assert.Null(TarSafeExtractor.NormalizeRelativePath("../etc/passwd"));
            Assert.Null(TarSafeExtractor.NormalizeRelativePath("/etc/passwd"));
            Assert.Throws<SandboxException>(() => TarSafeExtractor.ValidateSymlinkTarget("usr/bin/sh", "../../../etc/passwd"));
            TarSafeExtractor.ValidateSymlinkTarget("bin/sh", "/bin/busybox");
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void BoundedOutput_PreservesUtf8IntegrityAcrossHeadTailTruncation()
    {
        var output = new BoundedOutput(maxBytes: 128);
        var chunk = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("你好世界🚀", 40)));
        output.Append(chunk, chunk.Length);

        var snap = output.Snapshot();
        Assert.True(snap.Truncated);
        Assert.True(snap.DroppedBytes > 0);
        Assert.Contains("...[truncated]...", snap.Text);
        Assert.DoesNotContain('\uFFFD', snap.Text);
    }

    [Fact]
    public async Task SandboxManagerCore_Probes_Executes_CancelsTombstone_AndMarksInterruptedOnRestart()
    {
        var temp = Path.Combine(Path.GetTempPath(), "fufujiii-sbx-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var manifest = RuntimeManifest.Parse(SampleManifestJson);
            var installer = new FakeInstaller(manifest, Path.Combine(temp, "rootfs"));
            var runner = new FakeRunner();

            using (var manager = new SandboxManagerCore(temp, installer, runner))
            {
                Assert.Equal("notInstalled", manager.GetStatus().State);
                var status = manager.InstallRuntime();
                Assert.Equal("ready", status.State);

                var sid = Guid.NewGuid().ToString();
                var eid = Guid.NewGuid().ToString();
                manager.StartExecution(sid, eid, ["/usr/bin/python3", "-c", "print(42)"], ".", 5000);

                Assert.Throws<SandboxException>(() =>
                    manager.StartExecution(sid, eid, ["/bin/sh", "-c", "echo diff"], ".", 5000));

                LedgerEntry entry;
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                do
                {
                    await Task.Delay(25);
                    entry = manager.GetExecution(sid, eid);
                } while (!entry.IsTerminal && DateTimeOffset.UtcNow < deadline);

                Assert.Equal("exited", entry.State);
                Assert.Equal(0, entry.ExitCode);
                Assert.Equal("42\n", entry.Output.Text);

                var preCancelId = Guid.NewGuid().ToString();
                manager.CancelExecution(sid, preCancelId);
                var tombstoned = manager.StartExecution(sid, preCancelId, ["/bin/sh", "-c", "echo hi"], ".", 5000);
                Assert.Equal("cancelled", tombstoned.State);
            }

            var ledgerPath = Path.Combine(temp, "execution-ledger.json");
            var ledger = new ExecutionLedger(ledgerPath);
            var crashKey = new ExecutionKey(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
            ledger.Save([
                new LedgerEntry(crashKey, "{}", "running", null, new OutputSnapshot("", 0, false), 1000, null, "running", null),
            ]);
            var recovered = ledger.LoadAndMarkInterrupted(2000);
            Assert.Equal("interrupted", recovered.Single().State);
            Assert.Equal("host_restarted", recovered.Single().Error);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed class FakeInstaller(RuntimeManifest manifest, string rootfsPath) : ISandboxRuntimeInstaller
    {
        private bool _installed;
        public bool IsDeviceSupported(out string abi, out string? unsupportedReason)
        {
            abi = "arm64-v8a";
            unsupportedReason = null;
            return true;
        }
        public RuntimeManifest LoadManifest() => manifest;
        public string? FindInstalledRootfs(RuntimeManifest m) => _installed ? rootfsPath : null;
        public string Install(RuntimeManifest m)
        {
            Directory.CreateDirectory(rootfsPath);
            _installed = true;
            return rootfsPath;
        }
    }

    private sealed class FakeRunner : ISandboxProcessRunner
    {
        public ISandboxProcessHandle Start(SandboxLaunchSpec spec)
        {
            var outText = spec.Argv switch
            {
                ["/bin/sh", "-c", "printf FUFUJIII"] => "FUFUJIII",
                ["/usr/bin/python3", "-c", var code] when code.Contains("version_info", StringComparison.Ordinal) => "3.12",
                ["/usr/bin/python3", "-c", "print(42)"] => "42\n",
                _ => "ok\n",
            };
            return new FakeHandle(outText);
        }
    }

    private sealed class FakeHandle : ISandboxProcessHandle
    {
        public BoundedOutput Output { get; } = new();
        public FakeHandle(string text) => Output.Append(Encoding.UTF8.GetBytes(text));
        public Task<(int? ExitCode, bool DrainFailed)> WaitForExitAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<(int?, bool)>((0, false));
        public void Cancel() { }
    }
}
