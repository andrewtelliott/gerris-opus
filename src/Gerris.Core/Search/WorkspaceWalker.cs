using System.IO.Enumeration;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;

namespace Gerris.Core.Search;

/// <summary>
/// Lazy depth-first walk over workspace files in lexicographic path order (each level sorted case-insensitively,
/// ties ordinal). Excluded paths are skipped and excluded directories never entered; links are not followed (no
/// loops, no escapes); unreadable directories are skipped. Paths are canonical because the walk starts at the
/// canonical root. An optional cursor (path segments) resumes strictly after that path, pruning earlier subtrees.
/// </summary>
public static class WorkspaceWalker
{
    /// <summary>Order of sibling names within one directory: case-insensitive ordinal, ties broken ordinally.</summary>
    public static readonly IComparer<string> NameOrder = Comparer<string>.Create((a, b) =>
    {
        var byName = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        return byName != 0 ? byName : string.CompareOrdinal(a, b);
    });

    /// <summary>Listing options for tree walks: an inaccessible directory raises instead of looking empty.</summary>
    private static readonly EnumerationOptions StrictOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Lazily enumerates every non-excluded regular file under <paramref name="root"/> in walk order, as its
    /// workspace path and absolute path. Nothing is read until enumeration, and only as far as it is consumed.
    /// </summary>
    /// <param name="root">Workspace root the walk starts at.</param>
    /// <param name="exclusions">Rules for skipped files and directories that are never entered.</param>
    /// <param name="after">Optional cursor (path segments): only paths sorting strictly after it are returned.</param>
    public static IEnumerable<(WorkspacePath Path, string FullPath)> Files(WorkspaceRoot root, IgnoreRules exclusions, IReadOnlyList<string>? after = null) =>
        Walk(root, exclusions, WorkspacePath.Root, root.Path.Value, after, 0);

    /// <summary>One entry of a <see cref="Tree"/> walk; <see cref="Unreadable"/> marks a directory whose listing failed.</summary>
    public readonly record struct TreeEntry(WorkspacePath Path, string FullPath, bool IsDirectory, bool IsLink, bool Unreadable);

    /// <summary>
    /// Lazy pre-order walk of the entries below <paramref name="start"/>, at most <paramref name="maxDepth"/> levels deep
    /// (1 = direct children). Siblings are visited in <see cref="NameOrder"/>; a directory is yielded before its children.
    /// Only directories being descended into are listed, each at most once per walk, and nothing is listed until enumerated.
    /// Links are yielded but not entered; excluded entries are skipped with their subtrees. A subdirectory whose listing
    /// fails is yielded with <see cref="TreeEntry.Unreadable"/> and its children are omitted; failing to list
    /// <paramref name="start"/> itself throws. <paramref name="after"/> (segments below start) resumes strictly after that
    /// path in pre-order, listing only the directories on its path. <paramref name="onDirectoryListed"/> runs before each listing.
    /// </summary>
    public static IEnumerable<TreeEntry> Tree(WorkspaceRoot root, IgnoreRules exclusions, WorkspacePath start, string startFullPath, int maxDepth, IReadOnlyList<string>? after, Action? onDirectoryListed = null)
    {
        var children = List(startFullPath, StrictOptions, onDirectoryListed);
        foreach (var entry in Level(root, exclusions, start, startFullPath, children, maxDepth, after, 0, onDirectoryListed))
        {
            yield return entry;
        }
    }

    private static IEnumerable<TreeEntry> Level(WorkspaceRoot root, IgnoreRules exclusions, WorkspacePath relative, string directory,
        List<(string Name, bool IsDirectory, bool IsLink)> children, int levels, IReadOnlyList<string>? after, int depth, Action? onDirectoryListed)
    {
        children.Sort((a, b) => NameOrder.Compare(a.Name, b.Name));
        var bound = after is not null && depth < after.Count ? after[depth] : null;
        foreach (var (name, isDirectory, isLink) in children)
        {
            var order = bound is null ? 1 : NameOrder.Compare(name, bound);
            if (order < 0 || (order == 0 && !isDirectory))
            {
                continue; // sorts before the cursor, or is the cursor itself (yielded on an earlier page)
            }

            if (!WorkspacePath.TryParse(relative.IsRoot ? name : relative.Value + "/" + name, root.Rules, out var path, out _)
                || exclusions.IsExcluded(path, isDirectory))
            {
                continue;
            }

            var isCursor = order == 0;
            var full = Path.Combine(directory, name);
            var descend = isDirectory && !isLink && levels > 1;
            var below = descend ? TryList(full, onDirectoryListed) : null;
            if (!isCursor)
            {
                yield return new TreeEntry(path, full, isDirectory, isLink, descend && below is null);
            }

            if (below is null)
            {
                continue;
            }

            // Only the cursor's own directory resumes mid-way; a cursor that is this directory lists all its children.
            var deeper = isCursor && after!.Count > depth + 1 ? after : null;
            foreach (var entry in Level(root, exclusions, path, full, below, levels - 1, deeper, depth + 1, onDirectoryListed))
            {
                yield return entry;
            }
        }
    }

    private static List<(string Name, bool IsDirectory, bool IsLink)>? TryList(string directory, Action? onDirectoryListed)
    {
        try
        {
            return List(directory, StrictOptions, onDirectoryListed);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<(string Name, bool IsDirectory, bool IsLink)> List(string directory, EnumerationOptions options, Action? onDirectoryListed)
    {
        onDirectoryListed?.Invoke();
        return [.. new FileSystemEnumerable<(string, bool, bool)>(directory,
            (ref FileSystemEntry e) => (e.FileName.ToString(), e.IsDirectory, (e.Attributes & FileAttributes.ReparsePoint) != 0), options)];
    }

    private static IEnumerable<(WorkspacePath Path, string FullPath)> Walk(WorkspaceRoot root, IgnoreRules exclusions, WorkspacePath relative, string directory, IReadOnlyList<string>? after, int depth)
    {
        List<(string Name, bool IsDirectory, bool IsLink)> children;
        try
        {
            children = [.. new FileSystemEnumerable<(string, bool, bool)>(directory,
                (ref FileSystemEntry e) => (e.FileName.ToString(), e.IsDirectory, (e.Attributes & FileAttributes.ReparsePoint) != 0), OneLevel)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        children.Sort((a, b) => NameOrder.Compare(a.Name, b.Name));
        var bound = after is not null && depth < after.Count ? after[depth] : null;
        foreach (var (name, isDirectory, isLink) in children)
        {
            if (isLink)
            {
                continue;
            }

            var order = bound is null ? 1 : NameOrder.Compare(name, bound);
            if (order < 0 || (order == 0 && !isDirectory))
            {
                continue; // sorts before (or is) the cursor
            }

            if (!WorkspacePath.TryParse(relative.IsRoot ? name : relative.Value + "/" + name, root.Rules, out var path, out _)
                || exclusions.IsExcluded(path, isDirectory))
            {
                continue;
            }

            var full = Path.Combine(directory, name);
            if (isDirectory)
            {
                // Only the directory on the cursor's path resumes mid-way; later siblings are walked in full.
                foreach (var file in Walk(root, exclusions, path, full, order == 0 ? after : null, depth + 1))
                {
                    yield return file;
                }
            }
            else
            {
                yield return (path, full);
            }
        }
    }
}
