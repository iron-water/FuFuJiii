using System.Formats.Tar;

namespace FuFuJiii.Core.Sandbox;

/// <summary>
/// Safe tar extractor for Alpine/Python rootfs archives.
/// Enforces total byte budget, entry count cap, blocks path traversal, absolute paths,
/// device/FIFO nodes, escaping symlinks/hardlinks, and applies POSIX modes via host callback.
/// </summary>
public sealed class TarSafeExtractor
{
    public const int MaxEntries = 32_768;
    private readonly Action<string, int> _chmod;
    private readonly Action<string, string>? _createSymlink;
    private readonly Action<string, string>? _createHardlink;

    public TarSafeExtractor(
        Action<string, int>? chmod = null,
        Action<string, string>? createSymlink = null,
        Action<string, string>? createHardlink = null)
    {
        _chmod = chmod ?? (static (_, _) => { });
        _createSymlink = createSymlink;
        _createHardlink = createHardlink;
    }

    public void Extract(Stream tarStream, long maxTotalBytes, string destinationRoot)
    {
        var rootFull = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(rootFull);
        var rootPrefix = EnsureTrailingSeparator(rootFull);

        long writtenBytes = 0;
        var entryCount = 0;
        var dirModes = new List<(string Path, int Mode)>();

        using var reader = new TarReader(tarStream, leaveOpen: true);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry(copyData: false)) is not null)
        {
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                continue;

            entryCount++;
            if (entryCount > MaxEntries)
                throw new SandboxException("archive_too_many_entries");

            var normalized = NormalizeRelativePath(entry.Name);
            if (normalized is null)
            {
                if (entry.EntryType == TarEntryType.Directory && IsRootDirName(entry.Name))
                    continue;
                throw new SandboxException("archive_unsafe_path");
            }

            var targetPath = ResolveInsideRoot(rootFull, rootPrefix, normalized);
            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                EnsureNoSymlinkAncestor(rootFull, parentDir);

            var mode = (int)entry.Mode & 0x1ff;
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(targetPath);
                    dirModes.Add((targetPath, mode == 0 ? 0x1ed : mode));
                    break;

                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                    if (entry.Length < 0)
                        throw new SandboxException("archive_invalid_entry");
                    if (writtenBytes + entry.Length > maxTotalBytes)
                        throw new SandboxException("archive_budget_exceeded");
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);
                    if (File.Exists(targetPath))
                        File.Delete(targetPath);
                    using (var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        if (entry.DataStream is not null)
                        {
                            var buffer = new byte[65536];
                            long entryCopied = 0;
                            int n;
                            while ((n = entry.DataStream.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                entryCopied += n;
                                writtenBytes += n;
                                if (writtenBytes > maxTotalBytes || entryCopied > entry.Length)
                                    throw new SandboxException("archive_budget_exceeded");
                                output.Write(buffer, 0, n);
                            }
                        }
                    }
                    _chmod(targetPath, mode == 0 ? 0x1a4 : mode);
                    break;

                case TarEntryType.SymbolicLink:
                    var linkTarget = entry.LinkName ?? string.Empty;
                    ValidateSymlinkTarget(normalized, linkTarget);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);
                    if (File.Exists(targetPath))
                        File.Delete(targetPath);
                    if (_createSymlink is not null)
                        _createSymlink(targetPath, linkTarget);
                    else
                        File.CreateSymbolicLink(targetPath, linkTarget);
                    break;

                case TarEntryType.HardLink:
                    var hardTargetRel = NormalizeRelativePath(entry.LinkName ?? string.Empty)
                        ?? throw new SandboxException("archive_unsafe_link");
                    var hardTargetPath = ResolveInsideRoot(rootFull, rootPrefix, hardTargetRel);
                    if (!File.Exists(hardTargetPath))
                        throw new SandboxException("archive_unsafe_link");
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);
                    if (File.Exists(targetPath))
                        File.Delete(targetPath);
                    if (_createHardlink is not null)
                        _createHardlink(targetPath, hardTargetPath);
                    else
                        File.Copy(hardTargetPath, targetPath, overwrite: true);
                    break;

                default:
                    throw new SandboxException("archive_unsupported_entry_type");
            }
        }

        for (var i = dirModes.Count - 1; i >= 0; i--)
            _chmod(dirModes[i].Path, dirModes[i].Mode);
    }

    public static string? NormalizeRelativePath(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > 1024)
            return null;
        if (raw.Contains('\0') || raw.Contains('\\') || raw.Contains(':'))
            return null;
        if (raw.StartsWith('/'))
            return null;

        var trimmed = raw;
        while (trimmed.StartsWith("./", StringComparison.Ordinal))
            trimmed = trimmed[2..];
        trimmed = trimmed.TrimEnd('/');
        if (trimmed.Length == 0 || trimmed == ".")
            return null;

        var segments = trimmed.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
                return null;
            if (seg.Any(static c => c < 0x20 || c == 0x7f))
                return null;
        }
        return string.Join('/', segments);
    }

    public static void ValidateSymlinkTarget(string entryRelPath, string linkTarget)
    {
        if (string.IsNullOrEmpty(linkTarget) || linkTarget.Length > 1024 ||
            linkTarget.Contains('\0') || linkTarget.Contains('\\') ||
            linkTarget.Any(static c => c < 0x20 || c == 0x7f))
        {
            throw new SandboxException("archive_unsafe_link");
        }

        var stack = new Stack<string>();
        if (!linkTarget.StartsWith('/'))
        {
            var entrySegments = entryRelPath.Split('/');
            for (var i = 0; i < entrySegments.Length - 1; i++)
                stack.Push(entrySegments[i]);
        }

        foreach (var seg in linkTarget.Split('/'))
        {
            if (seg.Length == 0 || seg == ".")
                continue;
            if (seg == "..")
            {
                if (stack.Count == 0)
                    throw new SandboxException("archive_unsafe_link");
                stack.Pop();
            }
            else
            {
                stack.Push(seg);
            }
        }
    }

    private static bool IsRootDirName(string name) => name is "." or "./";

    private static string ResolveInsideRoot(string rootFull, string rootPrefix, string normalizedRel)
    {
        var combined = Path.GetFullPath(Path.Combine(rootFull, normalizedRel.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootPrefix, StringComparison.Ordinal))
            throw new SandboxException("archive_unsafe_path");
        return combined;
    }

    private static void EnsureNoSymlinkAncestor(string rootFull, string dirPath)
    {
        var current = Path.GetFullPath(dirPath);
        while (!string.Equals(current, rootFull, StringComparison.Ordinal))
        {
            if (Directory.Exists(current))
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new SandboxException("archive_unsafe_symlink_ancestor");
            }
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
}
