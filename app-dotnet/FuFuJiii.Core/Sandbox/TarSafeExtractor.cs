using System.Formats.Tar;

namespace FuFuJiii.Core.Sandbox;

/// <summary>Extracts verified runtime layers in a private, unpublished directory.</summary>
public sealed class TarSafeExtractor(
    Action<string, int>? chmod = null,
    Action<string, string>? createSymlink = null,
    Action<string, string>? createHardlink = null)
{
    public const int MaxEntries = 32_768;

    public void Extract(Stream tarStream, long maxTotalBytes, string destinationRoot,
        int maxEntries = MaxEntries, CancellationToken cancellationToken = default, bool debianLayer = false)
    {
        if (maxTotalBytes <= 0 || maxEntries is < 1 or > MaxEntries)
            throw new SandboxException("archive_budget_exceeded");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        RejectLink(root);
        Directory.CreateDirectory(root);
        var dirs = new List<(string Path, int Mode)>();
        var files = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long remaining = maxTotalBytes;
        var buffer = new byte[65536];
        var count = 0;
        // v1 caps regular payload. v2 also caps all decompressed metadata, padding and trailing bytes.
        using var limited = new LimitedStream(tarStream, debianLayer ? maxTotalBytes : long.MaxValue, cancellationToken);
        using var reader = new TarReader(limited, leaveOpen: true);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > maxEntries)
                throw new SandboxException("archive_too_many_entries");
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                continue;
            if (entry.EntryType == TarEntryType.Directory && entry.Name is "." or "./")
                continue;
            var name = Normalize(entry.Name, debianLayer) ?? throw new SandboxException("archive_unsafe_path");
            if (!seen.Add(name) || Path.GetFileName(name).StartsWith(".wh.", StringComparison.Ordinal))
                throw new SandboxException("archive_unsupported_entry_type");
            var path = Resolve(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var mode = (int)entry.Mode & 0x1ff;
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(path);
                    dirs.Add((path, mode == 0 ? 0x1ed : mode));
                    break;
                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                    if (entry.Length < 0 || entry.Length > remaining)
                        throw new SandboxException("archive_budget_exceeded");
                    // Replace the directory entry, never write through an old layer's hardlink.
                    if (File.Exists(path)) File.Delete(path);
                    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        for (var left = entry.Length; left > 0;)
                        {
                            var n = entry.DataStream?.Read(buffer, 0, (int)Math.Min(left, buffer.Length)) ?? 0;
                            if (n == 0) throw new SandboxException("archive_truncated");
                            output.Write(buffer, 0, n);
                            left -= n;
                        }
                    }
                    remaining -= entry.Length;
                    files.Add(name);
                    chmod?.Invoke(path, mode == 0 ? 0x1a4 : mode);
                    break;
                case TarEntryType.SymbolicLink:
                    var target = RelativeTarget(name, entry.LinkName);
                    if (createSymlink is null) File.CreateSymbolicLink(path, target);
                    else createSymlink(path, target);
                    break;
                case TarEntryType.HardLink:
                    var source = Normalize(entry.LinkName, debianLayer);
                    if (source is null || !files.Contains(source))
                        throw new SandboxException("archive_unsafe_link");
                    var existing = Resolve(root, source);
                    if (createHardlink is null)
                    {
                        remaining -= new FileInfo(existing).Length;
                        if (remaining < 0) throw new SandboxException("archive_budget_exceeded");
                        File.Copy(existing, path, overwrite: false);
                    }
                    else createHardlink(path, existing);
                    files.Add(name);
                    break;
                default:
                    throw new SandboxException("archive_unsupported_entry_type");
            }
        }
        if (debianLayer)
        {
            if (count == 0) throw new SandboxException("archive_truncated");
            while (limited.Read(buffer, 0, buffer.Length) > 0) { }
        }
        for (var i = dirs.Count - 1; i >= 0; --i)
            chmod?.Invoke(dirs[i].Path, dirs[i].Mode);
    }

    public static string? NormalizeRelativePath(string raw) => Normalize(raw, false);

    private static string? Normalize(string raw, bool debian)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > 1024 || raw.StartsWith('/') || raw.Contains('\\') ||
            raw.Any(static c => c < 0x20 || c == 0x7f)) return null;
        while (raw.StartsWith("./", StringComparison.Ordinal)) raw = raw[2..];
        var name = raw.TrimEnd('/');
        var parts = name.Split('/');
        // dpkg uses :arm64 suffixes. Never allow a drive, NTFS stream or first-component scheme.
        if (name.Contains(':') && (!debian || OperatingSystem.IsWindows() || parts[0].Contains(':'))) return null;
        if (parts.Length > 64 || parts.Any(static p => p.Length is 0 or > 255 || p is "." or "..")) return null;
        return name;
    }

    public static void ValidateSymlinkTarget(string entryRelPath, string linkTarget) =>
        _ = RelativeTarget(entryRelPath, linkTarget);

    // Convert guest-absolute links to relative links. Fold any '..' before creation so
    // an intermediate link cannot change how a later '..' is resolved by the host.
    private static string RelativeTarget(string entry, string target)
    {
        if (string.IsNullOrEmpty(target) || target.Length > 1024 || target.Contains('\\') || target.Contains(':') ||
            target.Any(static c => c < 0x20 || c == 0x7f)) throw new SandboxException("archive_unsafe_link");
        var parent = entry.Split('/')[..^1];
        List<string> parts = target.StartsWith('/') ? [] : [.. parent];
        foreach (var part in target.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part != "..") parts.Add(part);
            else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            else throw new SandboxException("archive_unsafe_link");
        }
        var common = 0;
        while (common < parent.Length && common < parts.Count && parent[common] == parts[common]) ++common;
        var result = string.Join('/', Enumerable.Repeat("..", parent.Length - common).Concat(parts.Skip(common)));
        return result.Length == 0 ? "." : result;
    }

    private static string Resolve(string root, string name)
    {
        var path = root;
        foreach (var part in name.Split('/'))
        {
            path = Path.Combine(path, part);
            RejectLink(path);
        }
        return path;
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new SandboxException("archive_unsafe_symlink_ancestor");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private sealed class LimitedStream(Stream input, long limit, CancellationToken token) : Stream
    {
        private long _remaining = limit;
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            var n = input.Read(buffer);
            if (n > _remaining) throw new SandboxException("archive_budget_exceeded");
            _remaining -= n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
