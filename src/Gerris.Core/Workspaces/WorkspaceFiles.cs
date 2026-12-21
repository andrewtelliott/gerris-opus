using System.IO.Enumeration;
using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Search;

namespace Gerris.Core.Workspaces;

public enum FileEntryKind
{
    File,
    Directory,
}

/// <summary>Metadata of one workspace entry. Producing it never opens the file.</summary>
/// <param name="IsLink">The entry itself is a symbolic link (its target decides <see cref="Kind"/> and <see cref="Length"/>).</param>
public sealed record FileEntry(WorkspacePath Path, FileEntryKind Kind, long Length, DateTimeOffset LastWriteUtc, bool IsLink, bool IsUnreadable = false)
{
    public string Name => Path.Name;
}

/// <param name="NextCursor">Opaque continuation for the next page; null on the last page.</param>
public sealed record FilePage(IReadOnlyList<FileEntry> Entries, string? NextCursor);

/// <summary>
/// Lazy, one-level-at-a-time access to the workspace tree. Listing a directory reads that directory only
/// (never descendants) and stats only the entries returned (never reads contents). Order is deterministic:
/// directories first, then names case-insensitively, ties broken ordinally. Entries matching
/// <paramref name="exclusions"/> are not listed; explicit metadata lookups are not filtered.
/// </summary>
public sealed class WorkspaceFiles(WorkspaceRoot root, IgnoreRules exclusions)
{
    public const int MaxPageSize = 5000;

    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    /// <summary>All immediate children of <paramref name="path"/> (G-050).</summary>
    public OperationResult<IReadOnlyList<FileEntry>> ListDirectory(string path)
    {
        var page = List(path, int.MaxValue, cursor: null);
        return page.IsSuccess ? OperationResult.Success(page.Value.Entries) : OperationResult<IReadOnlyList<FileEntry>>.Failure(page.Error);
    }

    /// <summary>
    /// Up to <paramref name="limit"/> children of <paramref name="path"/> following <paramref name="cursor"/>. Cursors are
    /// keyset positions, so entries added or removed between pages never cause duplicates, and entries sorting after the
    /// cursor are never skipped. A cursor from another directory or a malformed one is rejected.
    /// </summary>
    public OperationResult<FilePage> ListPage(string path, int limit, string? cursor)
    {
        if (limit is < 1 or > MaxPageSize)
        {
            return OperationResult<FilePage>.Failure(ErrorCodes.InvalidArgument, $"Page size must be between 1 and {MaxPageSize}.");
        }

        return List(path, limit, cursor);
    }

    /// <summary>Metadata of one file or directory (links resolved: the canonical target is described).</summary>
    public OperationResult<FileEntry> GetMetadata(string path)
    {
        var resolved = root.Resolve(path);
        if (!resolved.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(resolved.Error);
        }

        var entry = resolved.Value.Exists ? Describe(resolved.Value.Relative, resolved.Value.Absolute.Value, Directory.Exists(resolved.Value.Absolute.Value)) : null;
        return entry is null
            ? OperationResult<FileEntry>.Failure(ErrorCodes.NotFound, $"'{path}' does not exist.")
            : OperationResult.Success(entry);
    }

    /// <summary>
    /// Metadata of the directory entry itself (lstat-style; <paramref name="entry"/> comes from
    /// <see cref="WorkspaceRoot.ResolveEntry"/>). A link is never followed, so dangling links and links leaving the
    /// workspace are described too: <see cref="FileEntry.IsLink"/> true, length 0, the link's own timestamp, and
    /// <see cref="FileEntryKind.Directory"/> only when it currently resolves to a directory.
    /// </summary>
    internal static OperationResult<FileEntry> DescribeEntry(ResolvedPath entry)
    {
        var full = entry.Absolute.Value;
        var link = new FileInfo(full);
        var described = link.LinkTarget is not null
            ? new FileEntry(entry.Relative, Directory.Exists(full) ? FileEntryKind.Directory : FileEntryKind.File, 0, link.LastWriteTimeUtc, IsLink: true)
            : Describe(entry.Relative, full, Directory.Exists(full));
        return described is null
            ? OperationResult<FileEntry>.Failure(ErrorCodes.NotFound, $"'{entry.Relative}' does not exist.")
            : OperationResult.Success(described);
    }

    private OperationResult<FilePage> List(string path, int limit, string? cursor)
    {
        var resolved = root.Resolve(path);
        if (!resolved.IsSuccess)
        {
            return OperationResult<FilePage>.Failure(resolved.Error);
        }

        var directory = resolved.Value.Absolute.Value;
        if (!Directory.Exists(directory))
        {
            return File.Exists(directory)
                ? OperationResult<FilePage>.Failure(ErrorCodes.InvalidArgument, $"'{resolved.Value.Relative}' is a file, not a directory.")
                : OperationResult<FilePage>.Failure(ErrorCodes.NotFound, $"'{path}' does not exist.");
        }

        var directoryKey = root.Rules.Key(resolved.Value.Relative);
        Key? after = null;
        if (cursor is not null)
        {
            after = DecodeCursor(cursor, directoryKey);
            if (after is null)
            {
                return OperationResult<FilePage>.Failure(ErrorCodes.InvalidArgument, "The cursor is malformed or belongs to a different listing.");
            }
        }

        List<Key> keys;
        try
        {
            keys = [.. new FileSystemEnumerable<Key>(directory, (ref FileSystemEntry e) => new Key(e.IsDirectory, e.FileName.ToString()), OneLevel)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationResult<FilePage>.Failure(OperationError.FromException(exception));
        }

        // Names that are not valid workspace segments under these rules (e.g. "a\b" on Windows) are skipped.
        var parent = resolved.Value.Relative;
        var candidates = new List<(Key Key, WorkspacePath Path)>(keys.Count);
        foreach (var key in keys)
        {
            if ((after is null || Key.Comparer.Compare(key, after) > 0)
                && WorkspacePath.TryParse(parent.IsRoot ? key.Name : parent.Value + "/" + key.Name, root.Rules, out var child, out _)
                && !exclusions.IsExcluded(child, key.IsDirectory))
            {
                candidates.Add((key, child));
            }
        }

        var selected = candidates
            .OrderBy(c => c.Key, Key.Comparer)
            .Take(limit == int.MaxValue ? int.MaxValue : limit + 1)
            .ToList();
        var hasMore = selected.Count > limit;
        if (hasMore)
        {
            selected.RemoveAt(selected.Count - 1);
        }

        var entries = new List<FileEntry>(selected.Count);
        foreach (var (key, child) in selected)
        {
            if (Describe(child, Path.Combine(directory, key.Name), key.IsDirectory) is { } entry)
            {
                entries.Add(entry);
            }
        }

        return OperationResult.Success(new FilePage(entries, hasMore ? EncodeCursor(directoryKey, selected[^1].Key) : null));
    }

    /// <summary>
    /// Up to <paramref name="limit"/> entries below <paramref name="path"/> (the directory itself excluded), at most
    /// <paramref name="maxDepth"/> levels deep (1 = direct children), in pre-order: a directory precedes its children
    /// and siblings sort by <see cref="WorkspaceWalker.NameOrder"/>. <paramref name="cursor"/> is the last path of the
    /// previous page; entries after it in that order are never skipped, even when entries were added or removed between
    /// pages. Links are listed but never descended into; exclusions apply at every level. A subdirectory that cannot be
    /// listed is returned with <see cref="FileEntry.IsUnreadable"/> set. Work is lazy: only the directories the page
    /// needs are listed. <paramref name="onDirectoryListed"/> is called before each listing (diagnostics and tests).
    /// </summary>
    public OperationResult<FilePage> TreePage(string path, int maxDepth, int limit, string? cursor, Action? onDirectoryListed = null)
    {
        if (limit is < 1 or > MaxPageSize)
        {
            return OperationResult<FilePage>.Failure(ErrorCodes.InvalidArgument, $"Page size must be between 1 and {MaxPageSize}.");
        }

        if (maxDepth < 1)
        {
            return OperationResult<FilePage>.Failure(ErrorCodes.InvalidArgument, "Depth must be at least 1.");
        }

        var resolved = root.Resolve(path);
        if (!resolved.IsSuccess)
        {
            return OperationResult<FilePage>.Failure(resolved.Error);
        }

        var directory = resolved.Value.Absolute.Value;
        if (!Directory.Exists(directory))
        {
            return File.Exists(directory)
                ? OperationResult<FilePage>.Failure(ErrorCodes.InvalidArgument, $"'{resolved.Value.Relative}' is a file, not a directory.")
                : OperationResult<FilePage>.Failure(ErrorCodes.NotFound, $"'{path}' does not exist.");
        }

        var after = new List<string>();
        if (cursor is not null)
        {
            if (!WorkspacePath.TryParse(cursor, root.Rules, out var last, out _))
            {
                return OperationResult<FilePage>.Failure(ErrorCodes.InvalidArgument, "The cursor is not a workspace path.");
            }

            var prefix = resolved.Value.Relative.IsRoot ? string.Empty : resolved.Value.Relative.Value + "/";
            if (!last.Value.StartsWith(prefix, StringComparison.Ordinal) || last.Value.Length <= prefix.Length)
            {
                return OperationResult<FilePage>.Failure(ErrorCodes.InvalidArgument, $"The cursor is not below '{path}'.");
            }

            after.AddRange(last.Value[prefix.Length..].Split('/'));
        }

        var entries = new List<FileEntry>(limit);
        var hasMore = false;
        try
        {
            foreach (var item in WorkspaceWalker.Tree(root, exclusions, resolved.Value.Relative, directory, maxDepth, after.Count == 0 ? null : after, onDirectoryListed))
            {
                if (Describe(item.Path, item.FullPath, item.IsDirectory, item.Unreadable) is not { } entry)
                {
                    continue; // vanished since it was listed
                }

                if (entries.Count == limit)
                {
                    hasMore = true; // one entry past the page proves there is more; it belongs to the next page
                    break;
                }

                entries.Add(entry);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationResult<FilePage>.Failure(OperationError.FromException(exception));
        }

        return OperationResult.Success(new FilePage(entries, hasMore ? entries[^1].Path.Value : null));
    }

    /// <summary>Stats one entry (no content access); null if it vanished meanwhile. An unreadable directory keeps its entry.</summary>
    private static FileEntry? Describe(WorkspacePath path, string fullPath, bool isDirectory, bool unreadable = false)
    {
        FileSystemInfo info = isDirectory ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
        if (!info.Exists)
        {
            return null;
        }

        return new FileEntry(
            path,
            isDirectory ? FileEntryKind.Directory : FileEntryKind.File,
            info is FileInfo file ? file.Length : 0,
            info.LastWriteTimeUtc,
            info.Attributes.HasFlag(FileAttributes.ReparsePoint),
            unreadable);
    }

    private static string EncodeCursor(string directoryKey, Key last) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"v1\0{directoryKey}\0{(last.IsDirectory ? 'd' : 'f')}\0{last.Name}"));

    private static Key? DecodeCursor(string cursor, string directoryKey)
    {
        string text;
        try
        {
            text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
        }
        catch (FormatException)
        {
            return null;
        }

        // NUL separates fields: it cannot occur in a path or file name on any supported platform.
        var parts = text.Split('\0', 4);
        return parts.Length == 4 && parts[0] == "v1" && parts[1] == directoryKey && parts[2] is "d" or "f" && parts[3].Length > 0
            ? new Key(parts[2] == "d", parts[3])
            : null;
    }

    private sealed record Key(bool IsDirectory, string Name)
    {
        public static IComparer<Key> Comparer { get; } = Comparer<Key>.Create((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
            {
                return a.IsDirectory ? -1 : 1;
            }

            var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.CompareOrdinal(a.Name, b.Name);
        });
    }
}
