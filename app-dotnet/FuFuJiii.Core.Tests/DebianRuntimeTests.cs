using System.Formats.Tar;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FuFuJiii.Core.Sandbox;
using Xunit;

namespace FuFuJiii.Core.Tests;

public sealed class DebianRuntimeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("s6-test-");
    public void Dispose() => _root.Delete(recursive: true);

    private static string Lock([CallerFilePath] string source = "") => File.ReadAllText(Path.Combine(
        Path.GetDirectoryName(source)!, "..", "..", "shared", "sandbox", "debian", "runtime.json"));

    [Fact]
    public void PackagedLock_BoundsPeakStorageAndBindsAllLayerMetadata()
    {
        var m = RuntimeManifest.Parse(Lock());
        Assert.Equal(2, m.SchemaVersion);
        Assert.Equal(142723852L, m.Archives.Sum(a => a.CompressedBytes));
        Assert.Equal(528L * 1024 * 1024, m.Archives.Sum(a => a.MaxBytes));
        Assert.Equal(560L * 1024 * 1024 + 67847012 + 31000L * 4096, m.RequiredFreeBytes(4096));
        Assert.Equal(31000L * 12288, m.RequiredFreeBytes(16384) - m.RequiredFreeBytes(4096));
        Assert.Throws<SandboxException>(() => m.RequiredFreeBytes(0));
        var updated = m.Archives[0] with { CompressedBytes = m.Archives[0].CompressedBytes - 1 };
        Assert.NotEqual(m.ComputeFingerprint(), (m with { Archives = [updated, .. m.Archives.Skip(1)] }).ComputeFingerprint());
        Assert.NotEqual(m.ComputeFingerprint(), (m with { Archives = m.Archives.Reverse().ToArray() }).ComputeFingerprint());
        Assert.NotEqual(m.ComputeFingerprint(), (m with { ImageSha256 = new string('a', 64) }).ComputeFingerprint());
    }

    [Fact]
    public void PackagedLock_RejectsUnknownFieldsDuplicatesAndInvalidBudgets()
    {
        Assert.Throws<SandboxException>(() => RuntimeManifest.Parse(Lock().Insert(1, "\"schemaVersion\":2,")));
        foreach (var (field, value) in new (string, JsonNode)[]
        {
            ("url", "https://example.invalid/"), ("asset", "sandbox/file"), ("compressedBytes", 0),
            ("maxBytes", long.MaxValue), ("maxEntries", 32768), ("sha256", new string('0', 64) + "\n"),
        })
        {
            var doc = JsonNode.Parse(Lock())!;
            doc["archives"]![0]![field] = value;
            Assert.Throws<SandboxException>(() => RuntimeManifest.Parse(doc.ToJsonString()));
        }
        var duplicate = JsonNode.Parse(Lock())!;
        duplicate["archives"]![1] = duplicate["archives"]![0]!.DeepClone();
        Assert.Throws<SandboxException>(() => RuntimeManifest.Parse(duplicate.ToJsonString()));
    }

    [Fact]
    public void Publish_ProbesBeforeRename_PreservesOtherRootsAndRecoversAfterFailure()
    {
        var dir = Path.Combine(_root.FullName, "runtime");
        var previous = Directory.CreateDirectory(Path.Combine(dir, "alpine-v1"));
        var abandoned = Directory.CreateDirectory(Path.Combine(dir, ".staging-" + Guid.NewGuid().ToString("N")));
        var workspace = Directory.CreateDirectory(Path.Combine(_root.FullName, "workspaces", "project"));
        var sentinel = Path.Combine(workspace.FullName, "user.txt");
        File.WriteAllText(sentinel, "kept");
        var manifest = RuntimeManifest.Parse(Lock());
        int populated = 0;
        void Populate(string root)
        {
            ++populated;
            File.WriteAllText(Path.Combine(root, "probe"), "staged");
        }
        void Verify(string root)
        {
            Assert.Equal("staged", File.ReadAllText(Path.Combine(root, "probe")));
            Assert.Null(RuntimePublication.Find(dir, manifest));
        }
        Assert.Throws<SandboxException>(() => RuntimePublication.InstallVerified(dir, manifest,
            () => throw new SandboxException("insufficient_storage"), Populate, Verify, default));
        Assert.Equal(0, populated);
        Assert.False(Directory.Exists(abandoned.FullName));
        Assert.Throws<SandboxException>(() => RuntimePublication.InstallVerified(dir, manifest, () => { }, Populate,
            root => { Verify(root); throw new SandboxException("runtime_health_failed"); }, default));
        Assert.Null(RuntimePublication.Find(dir, manifest));
        Assert.Empty(Directory.EnumerateDirectories(dir, ".staging-*"));
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => RuntimePublication.InstallVerified(dir, manifest,
            () => { }, Populate, _ => cancel.Cancel(), cancel.Token));
        Assert.Empty(Directory.EnumerateDirectories(dir, ".staging-*"));
        var published = RuntimePublication.InstallVerified(dir, manifest, () => { }, Populate, Verify, default);
        Assert.Equal(published, RuntimePublication.Find(dir, manifest));
        bool reprobed = false;
        Assert.Equal(published, RuntimePublication.InstallVerified(dir, manifest, () => throw new InvalidOperationException(),
            Populate, _ => reprobed = true, default));
        Assert.True(reprobed);
        Assert.Equal(3, populated);
        Assert.Throws<SandboxException>(() => RuntimePublication.InstallVerified(dir, manifest, () => { }, Populate,
            _ => throw new SandboxException("runtime_health_failed"), default));
        Assert.Null(RuntimePublication.Find(dir, manifest));
        Assert.Equal(published, RuntimePublication.InstallVerified(dir, manifest, () => { }, Populate, Verify, default));
        Assert.True(Directory.Exists(previous.FullName));
        Assert.Equal("kept", File.ReadAllText(sentinel));
    }

    [Fact]
    public void Tasks_HaveIndependentScratchAndOnlyInterruptedSlotsAreSwept()
    {
        var stale = Directory.CreateDirectory(Path.Combine(_root.FullName, "task-" + Guid.NewGuid().ToString("N")));
        var keep = Directory.CreateDirectory(Path.Combine(_root.FullName, "task-user"));
        var first = RuntimePublication.CreateTaskDirectory(_root.FullName);
        var second = RuntimePublication.CreateTaskDirectory(_root.FullName);
        Assert.NotEqual(first, second);
        Assert.False(Directory.Exists(stale.FullName));
        Assert.True(Directory.Exists(first));
        RuntimePublication.DeleteScratch(first);
        Assert.True(Directory.Exists(second));
        Assert.Throws<SandboxException>(() => RuntimePublication.DeleteScratch(keep.FullName));
        Assert.True(Directory.Exists(keep.FullName));
    }

    private static MemoryStream Tar(params TarEntry[] entries)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Ustar, leaveOpen: true))
            foreach (var entry in entries) writer.WriteEntry(entry);
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public void Tar_RebasesAbsoluteLinksAndRejectsHardLinksToAnythingExceptRegularFiles()
    {
        string? target = null;
        var extractor = new TarSafeExtractor(createSymlink: (_, link) => target = link);
        using var stream = Tar(new UstarTarEntry(TarEntryType.SymbolicLink, "etc/alternatives/sh") { LinkName = "/usr/bin/dash" },
            new UstarTarEntry(TarEntryType.HardLink, "copy") { LinkName = "etc/alternatives/sh" });
        var error = Assert.Throws<SandboxException>(() => extractor.Extract(stream, 8192, _root.FullName, debianLayer: true));
        Assert.Equal("archive_unsafe_link", error.Code);
        Assert.Equal("../../usr/bin/dash", target);
        Assert.Throws<SandboxException>(() => TarSafeExtractor.ValidateSymlinkTarget("a", "x/../../escape"));
    }

    [Fact]
    public void Tar_BoundsPaddingAndCountsAndRejectsDuplicateAndWhiteout()
    {
        UstarTarEntry Dir(string name) => new(TarEntryType.Directory, name);
        var extractor = new TarSafeExtractor();
        using var padded = Tar(Dir("d"));
        Assert.Equal("archive_budget_exceeded", Assert.Throws<SandboxException>(() =>
            extractor.Extract(padded, 512, _root.FullName, debianLayer: true)).Code);
        using var many = Tar(Dir("one"), Dir("two"));
        Assert.Equal("archive_too_many_entries", Assert.Throws<SandboxException>(() =>
            extractor.Extract(many, 8192, _root.FullName, maxEntries: 1)).Code);
        using var dup = Tar(Dir("x"), Dir("./x"));
        Assert.Throws<SandboxException>(() => extractor.Extract(dup, 8192, _root.FullName));
        using var whiteout = Tar(new UstarTarEntry(TarEntryType.RegularFile, ".wh.etc"));
        Assert.Throws<SandboxException>(() => extractor.Extract(whiteout, 8192, _root.FullName));
    }

    [Fact]
    public void Manager_RequiresAllDebianProbesBeforePublicationAndRechecksOffline()
    {
        var dir = Path.Combine(_root.FullName, "runtime");
        var installer = new Installer(dir, RuntimeManifest.Parse(Lock()));
        var runner = new ProbeRunner();
        using (var manager = new SandboxManagerCore(_root.FullName, installer, runner))
        {
            Assert.Equal("notInstalled", manager.GetStatus().State);
            Assert.Equal(0, installer.Populated);
            var error = Assert.Throws<SandboxException>(() => manager.InstallRuntime());
            Assert.Equal("runtime_health_failed", error.Code);
            Assert.Equal("error", manager.GetStatus().State);
            Assert.Null(installer.FindInstalledRootfs(installer.LoadManifest()));
            Assert.Empty(Directory.EnumerateDirectories(dir, ".staging-*"));
            runner.GitOk = true;
            Assert.Equal("ready", manager.InstallRuntime().State);
        }
        using var restarted = new SandboxManagerCore(_root.FullName, installer, runner);
        Assert.Equal("installedUnverified", restarted.GetStatus().State);
        Assert.Equal(6, runner.Calls);
        Assert.Equal("ready", restarted.InstallRuntime().State);
        Assert.Equal(9, runner.Calls);
        Assert.Equal(2, installer.Populated);
    }

    private sealed class Installer(string dir, RuntimeManifest manifest) : ISandboxRuntimeInstaller
    {
        public int Populated { get; private set; }
        public bool IsDeviceSupported(out string abi, out string? reason) { abi = manifest.Abi; reason = null; return true; }
        public RuntimeManifest LoadManifest() => manifest;
        public string? FindInstalledRootfs(RuntimeManifest m) => RuntimePublication.Find(dir, m);
        public string Install(RuntimeManifest m) => throw new InvalidOperationException();
        public string InstallVerified(RuntimeManifest m, Action<string> verify, CancellationToken token) =>
            RuntimePublication.InstallVerified(dir, m, () => { }, _ => ++Populated, verify, token);
    }

    private sealed class ProbeRunner : ISandboxProcessRunner
    {
        public bool GitOk { get; set; }
        public int Calls { get; private set; }
        public ISandboxProcessHandle Start(SandboxLaunchSpec spec)
        {
            ++Calls;
            var text = spec.Argv switch
            {
                ["/bin/sh", "-c", "printf FUFUJIII"] => "FUFUJIII",
                ["/usr/bin/python3", "-c", var code] when code.Contains("CS_GNU_LIBC_VERSION") && code.Contains("ssl") => "3",
                ["/usr/bin/git", "--version"] => GitOk ? "git version 2.47.3\n" : "unavailable",
                _ => throw new InvalidOperationException(),
            };
            return new ProbeHandle(text);
        }
    }

    private sealed class ProbeHandle : ISandboxProcessHandle
    {
        public BoundedOutput Output { get; } = new();
        public ProbeHandle(string text) => Output.Append(System.Text.Encoding.UTF8.GetBytes(text));
        public Task<(int? ExitCode, bool DrainFailed)> WaitForExitAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<(int?, bool)>((0, false));
        public void Cancel() { }
    }

    private sealed class Feed(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ++Requests;
            return Task.FromResult(reply(request));
        }
    }

    private static RuntimeArchive Fixture => new("", Convert.ToHexString(SHA256.HashData("data"u8)), 512) { CompressedBytes = 4 };

    [Theory]
    [InlineData("fake", "archive_hash_mismatch")]
    [InlineData("too long", "archive_length_mismatch")]
    public async Task Download_RejectsTamperedContentWithoutRetry(string body, string code)
    {
        var handler = new Feed(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        using var downloader = new RuntimeLayerDownloader(handler);
        using var staging = new MemoryStream();
        var error = await Assert.ThrowsAsync<SandboxException>(() => downloader.DownloadAsync(Fixture, staging, default));
        Assert.Equal(code, error.Code);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Download_MirrorMissUsesAnonymousRegistryOnlyAndNeverForwardsBearer()
    {
        var handler = new Feed(request =>
        {
            var host = request.RequestUri!.Host;
            if (host == "registry-1.docker.io")
            {
                Assert.Equal("anonymous", request.Headers.Authorization?.Parameter);
                return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                    { Headers = { Location = new Uri("https://production.cloudfront.docker.com/public") } };
            }
            Assert.Null(request.Headers.Authorization);
            return host switch
            {
                "mirror.gcr.io" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "auth.docker.io" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"token\":\"anonymous\"}") },
                "production.cloudfront.docker.com" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data") },
                _ => throw new InvalidOperationException(),
            };
        });
        using var downloader = new RuntimeLayerDownloader(handler);
        using var staging = new MemoryStream();
        await downloader.DownloadAsync(Fixture, staging, default);
        Assert.Equal(0, staging.Position);
        Assert.Equal("data"u8.ToArray(), staging.ToArray());
        Assert.Equal(4, handler.Requests);
    }

    [Fact]
    public async Task Download_CancellationAndUntrustedRedirectStopBeforeAnotherRequest()
    {
        var handler = new Feed(_ => new HttpResponseMessage(HttpStatusCode.Found)
            { Headers = { Location = new Uri("http://example.invalid/unsafe") } });
        using var downloader = new RuntimeLayerDownloader(handler);
        using var staging = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(Fixture, staging, new CancellationToken(true)));
        Assert.Equal(0, handler.Requests);
        var error = await Assert.ThrowsAsync<SandboxException>(() => downloader.DownloadAsync(Fixture, staging, default));
        Assert.Equal("runtime_redirect_rejected", error.Code);
        Assert.Equal(1, handler.Requests);
    }
}
