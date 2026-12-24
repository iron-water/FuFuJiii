using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Android.OS;
using FuFuJiii.Core.Sandbox;

namespace FuFuJiii.Android.Sandbox;

/// <summary>Executes the packaged, local-only Git for the host's private checkpoint repository.</summary>
internal sealed class AndroidCheckpointGit : ICheckpointGit
{
    private const string Library = "libfufujiii_git_exec.so";
    private const string DigestAsset = "sandbox/native-git.sha256";
    private const int StreamLimit = 1024 * 1024;
    private readonly string _executable;

    private AndroidCheckpointGit(string executable) => _executable = executable;

    // Session selection calls this synchronous integrity check on a worker thread.
    public static AndroidCheckpointGit? TryCreate(global::Android.Content.Context context)
    {
        if ((int)Build.VERSION.SdkInt < 26 || RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ||
            Build.SupportedAbis?.Contains("arm64-v8a", StringComparer.Ordinal) != true)
            return null;

        try
        {
            if (context.ApplicationInfo?.NativeLibraryDir is not { Length: > 0 } nativeDir ||
                !Path.IsPathFullyQualified(nativeDir) || context.Assets is not { } assets) return null;
            var executable = Path.Combine(nativeDir, Library);
            if (!File.Exists(executable)) return null;

            using var digest = assets.Open(DigestAsset);
            Span<byte> hex = stackalloc byte[64];
            digest.ReadExactly(hex);
            // Accept a single optional LF or CRLF after the 64 ASCII hex digits.
            var ending = digest.ReadByte();
            if (ending != -1)
            {
                if (ending == '\r') ending = digest.ReadByte();
                if (ending != '\n' || digest.ReadByte() != -1) throw new InvalidDataException();
            }
            using var binary = File.OpenRead(executable);
            if (binary.Length == 0 || !Convert.ToHexString(SHA256.HashData(binary))
                    .Equals(Encoding.ASCII.GetString(hex), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            return new AndroidCheckpointGit(executable);
        }
        catch (Exception ex) when (ex is FileNotFoundException or Java.IO.FileNotFoundException)
        {
            return null;
        }
        catch (Exception)
        {
            global::Android.Util.Log.Warn("CheckpointGit", "Native Git verification failed. Checkpoints disabled.");
            return null;
        }
    }

    public Task<GitRunResult> RunAsync(string directory, IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<string> arguments, CancellationToken ct) => Task.Run(async () =>
    {
        // Git only treats a basename beginning with "git-" as a dashed builtin. This library is Git itself.
        var command = new List<string>(arguments.Count + 1) { _executable };
        command.AddRange(arguments);
        using var cwd = new Java.IO.File(directory);
        using var builder = new Java.Lang.ProcessBuilder(command);
        builder.Directory(cwd);
        builder.RedirectErrorStream(false);
        var env = builder.Environment() ?? throw new IOException("无法设置检查点进程环境。");
        env.Clear();
        foreach (var (key, value) in environment) env[key] = value;

        ct.ThrowIfCancellationRequested();
        using var child = builder.Start() ?? throw new IOException("检查点进程未启动。");
        Task<Capture>? stdout = null, stderr = null;
        int exitCode;
        try
        {
            child.OutputStream?.Dispose(); // EOF on the child's stdin.
            stdout = DrainAsync(child.InputStream);
            stderr = DrainAsync(child.ErrorStream);
            // Keep cancellation off the caller's thread. A failed reader must also unblock a writer on a full pipe.
            while (!ct.IsCancellationRequested && !stdout.IsFaulted && !stderr.IsFaulted)
                if (child.WaitFor(50, Java.Util.Concurrent.TimeUnit.Milliseconds)) break;
        }
        finally
        {
            if (child.IsAlive) child.DestroyForcibly();
            exitCode = child.WaitFor();
            try { await Task.WhenAll(stdout ?? Task.CompletedTask, stderr ?? Task.CompletedTask).ConfigureAwait(false); }
            finally { ct.ThrowIfCancellationRequested(); }
        }

        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        return new GitRunResult(exitCode, output.Text, error.Text, output.Truncated || error.Truncated);
    }, ct);

    private readonly record struct Capture(string Text, bool Truncated);

    private static Task<Capture> DrainAsync(Stream? pipe) => Task.Factory.StartNew(() =>
    {
        using var input = pipe ?? throw new IOException("无法读取检查点进程输出。");
        using var prefix = new MemoryStream();
        var buffer = new byte[8192];
        var truncated = false;
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            // Continue through EOF even once the retained prefix is full.
            var keep = Math.Min(count, StreamLimit - (int)prefix.Length);
            if (keep > 0) prefix.Write(buffer, 0, keep);
            if (keep < count) truncated = true;
        }

        // One-byte replacements keep even malformed output within the byte budget. Leave an incomplete
        // final UTF-8 sequence in the decoder when the prefix ends in the middle of a character.
        var decoder = Encoding.UTF8.GetDecoder();
        decoder.Fallback = new DecoderReplacementFallback("?");
        var bytes = prefix.GetBuffer().AsSpan(0, (int)prefix.Length);
        var chars = new char[bytes.Length];
        var length = decoder.GetChars(bytes, chars, flush: !truncated);
        return new Capture(new string(chars, 0, length), truncated);
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
