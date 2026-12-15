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
