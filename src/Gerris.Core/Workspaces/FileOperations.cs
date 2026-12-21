using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Core.Workspaces;

/// <summary>
/// Workspace file mutations shared by explorer, MCP and headless. Every path is confined by
/// <see cref="WorkspaceRoot.Resolve"/>; operations that touch open documents keep the document registry consistent.
/// </summary>
public sealed class FileOperations(WorkspaceRoot root, DocumentRegistry documents)
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly WorkspaceFiles _metadata = new(root, IgnoreRules.None);

    /// <summary>Creates a new file (missing parent directories inside the root are created); fails if anything exists there.</summary>
    public OperationResult<FileEntry> CreateFile(string path, string initialText = "")
    {
        var target = ResolveNew(path);
        if (!target.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(target.Error);
        }

        var full = target.Value.Absolute.Value;
        return Run(target.Value, () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(Utf8NoBom.GetBytes(initialText));
        });
    }

    /// <summary>Creates a directory (and missing parents); fails if a file or directory already exists there.</summary>
    public OperationResult<FileEntry> CreateDirectory(string path)
    {
        var target = ResolveNew(path);
        if (!target.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(target.Error);
        }

        return Run(target.Value, () => Directory.CreateDirectory(target.Value.Absolute.Value));
    }

    /// <summary>
    /// Renames or moves a file, directory or link (the entry itself, never a link's target). Open documents at or below
    /// the source keep their live buffer, version, undo history and dirty state and answer to their new paths.
    /// An existing destination is refused unless <paramref name="overwrite"/> (files only); a destination that is an
    /// open document, a directory moved into itself, or any failure leaves disk and registry unchanged.
    /// The result describes the moved entry itself: for a link, the link (never its target).
    /// </summary>
    public OperationResult<FileEntry> Move(string source, string destination, bool overwrite = false)
    {
        var from = root.ResolveEntry(source);
        if (!from.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(from.Error);
        }

        if (from.Value.Relative.GitMetadataProblem() is { } fromGit)
        {
            return OperationResult<FileEntry>.Failure(fromGit);
        }

        if (!from.Value.Exists || from.Value.Relative.IsRoot)
        {
            return OperationResult<FileEntry>.Failure(from.Value.Relative.IsRoot ? ErrorCodes.InvalidArgument : ErrorCodes.NotFound,
                from.Value.Relative.IsRoot ? "The workspace root cannot be moved." : $"'{source}' does not exist.");
        }

        var to = root.ResolveEntry(destination);
        if (!to.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(to.Error);
        }

        if (to.Value.Relative.GitMetadataProblem() is { } toGit)
        {
            return OperationResult<FileEntry>.Failure(toGit);
        }

        var rules = root.Rules;
        var sameEntry = rules.SameFile(from.Value.Relative, to.Value.Relative);
        if (sameEntry && from.Value.Relative.Value == to.Value.Relative.Value)
        {
            return WorkspaceFiles.DescribeEntry(to.Value);
        }

        var sourcePath = from.Value.Absolute.Value;
        var targetPath = to.Value.Absolute.Value;
        var isDirectory = Directory.Exists(sourcePath) && new FileInfo(sourcePath).LinkTarget is null;
        if (!sameEntry)
        {
            if (to.Value.Relative.IsRoot || (isDirectory && to.Value.Relative.IsWithin(from.Value.Relative, rules)))
            {
                return OperationResult<FileEntry>.Failure(ErrorCodes.InvalidArgument, $"'{from.Value.Relative}' cannot be moved into itself.");
            }

            if (to.Value.Exists && (!overwrite || isDirectory || Directory.Exists(targetPath)))
            {
                return OperationResult<FileEntry>.Failure(ErrorCodes.AlreadyExists,
                    overwrite ? $"'{to.Value.Relative}' exists and only files can be overwritten." : $"'{to.Value.Relative}' already exists.");
            }

            var parentProblem = CheckAncestors(to.Value.Relative);
            if (parentProblem is not null)
            {
                return OperationResult<FileEntry>.Failure(parentProblem);
            }
        }

        var moves = documents.OpenDocuments
            .Where(d => d.Id.Path.IsWithin(from.Value.Relative, rules))
            .Select(d => (d, Rebase(d.Id.Path, from.Value.Relative, to.Value.Relative)))
            .ToList();
        var moved = documents.Relocate(moves, () => Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            if (sameEntry)
            {
                // Case-only rename on a case-insensitive volume: go through a temporary name.
                var temporary = Path.Combine(Path.GetDirectoryName(sourcePath)!, $".gerris-rename-{Guid.NewGuid():N}");
                MoveEntry(sourcePath, temporary, isDirectory, overwrite: false);
                MoveEntry(temporary, targetPath, isDirectory, overwrite: false);
            }
            else
            {
                MoveEntry(sourcePath, targetPath, isDirectory, overwrite);
            }
        }));
        return moved.IsSuccess ? WorkspaceFiles.DescribeEntry(to.Value) : OperationResult<FileEntry>.Failure(moved.Error);
    }

    /// <summary>
    /// Renames an entry within its own folder. <paramref name="newName"/> is a single name: empty, <c>.</c>, <c>..</c>
    /// or containing a separator is refused (<c>invalid_argument</c>). A collision is refused as for a move, and open
    /// documents follow the entry as they do for a move.
    /// </summary>
    public OperationResult<FileEntry> Rename(string path, string newName)
    {
        if (string.IsNullOrEmpty(newName) || newName is "." or ".." || newName.IndexOfAny(['/', '\\']) >= 0)
        {
            return OperationResult<FileEntry>.Failure(ErrorCodes.InvalidArgument, "newName must be a single name without separators.");
        }

        var from = root.ResolveEntry(path);
        if (!from.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(from.Error);
        }

        var relative = from.Value.Relative.Value;
        var slash = relative.LastIndexOf('/');
        var destination = slash < 0 ? newName : string.Concat(relative.AsSpan(0, slash + 1), newName);
        return Move(relative, destination);
    }

    /// <summary>
    /// Copies a file, link or directory tree (links inside are recreated as links, never followed). The copy is built
    /// under a temporary name beside the destination and renamed into place, so a failure part-way leaves nothing
    /// behind. An existing destination is refused unless <paramref name="overwrite"/> (file over file only); copying
    /// a directory into itself is refused. Content comes from disk, not from unsaved buffers.
    /// The result describes the new entry itself: for a copied link, the new link (never its target).
    /// </summary>
    public OperationResult<FileEntry> Copy(string source, string destination, bool overwrite = false)
    {
        var from = root.ResolveEntry(source);
        if (!from.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(from.Error);
        }

        if (!from.Value.Exists || from.Value.Relative.IsRoot)
        {
            return OperationResult<FileEntry>.Failure(from.Value.Relative.IsRoot ? ErrorCodes.InvalidArgument : ErrorCodes.NotFound,
                from.Value.Relative.IsRoot ? "The workspace root cannot be copied." : $"'{source}' does not exist.");
        }

        var to = root.ResolveEntry(destination);
        if (!to.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(to.Error);
        }

        if (to.Value.Relative.GitMetadataProblem() is { } toGit)
        {
            return OperationResult<FileEntry>.Failure(toGit);
        }

        var sourcePath = from.Value.Absolute.Value;
        var targetPath = to.Value.Absolute.Value;
        var isLink = new FileInfo(sourcePath).LinkTarget is not null;
        var isDirectory = !isLink && Directory.Exists(sourcePath);
        if (to.Value.Relative.IsRoot || to.Value.Relative.IsWithin(from.Value.Relative, root.Rules))
        {
            return OperationResult<FileEntry>.Failure(ErrorCodes.InvalidArgument, $"'{from.Value.Relative}' cannot be copied onto or into itself.");
        }

        if (to.Value.Exists && (!overwrite || isDirectory || Directory.Exists(targetPath)))
        {
            return OperationResult<FileEntry>.Failure(ErrorCodes.AlreadyExists,
                overwrite ? $"'{to.Value.Relative}' exists and only files can be overwritten." : $"'{to.Value.Relative}' already exists.");
        }

        var parentProblem = CheckAncestors(to.Value.Relative);
        if (parentProblem is not null)
        {
            return OperationResult<FileEntry>.Failure(parentProblem);
        }

        var parent = Path.GetDirectoryName(targetPath)!;
        var temporary = Path.Combine(parent, $".gerris-copy-{Guid.NewGuid():N}");
        var copied = Try(() =>
        {
            Directory.CreateDirectory(parent);
            try
            {
                CopyEntry(sourcePath, temporary);
                MoveEntry(temporary, targetPath, isDirectory, overwrite);
            }
            catch
            {
                DeleteQuietly(temporary);
                throw;
            }
        });
        return copied.IsSuccess ? WorkspaceFiles.DescribeEntry(to.Value) : OperationResult<FileEntry>.Failure(copied.Error);
    }

    /// <summary>
    /// Deletes a file, link (the link only, never its target) or directory. A non-empty directory needs
    /// <paramref name="recursive"/>. A dirty open document at or below the path refuses the whole delete
    /// (<c>invalid_state</c>, reason <c>unsaved_changes</c>); clean open documents there are closed afterwards.
    /// </summary>
    public OperationResult<Unit> Delete(string path, bool recursive = false)
    {
        var target = root.ResolveEntry(path);
        if (!target.IsSuccess)
        {
            return OperationResult<Unit>.Failure(target.Error);
        }

        if (target.Value.Relative.GitMetadataProblem() is { } targetGit)
        {
            return OperationResult<Unit>.Failure(targetGit);
        }

        if (target.Value.Relative.IsRoot)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, "The workspace root cannot be deleted.");
        }

        if (!target.Value.Exists)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.NotFound, $"'{path}' does not exist.");
        }

        var full = target.Value.Absolute.Value;
        var isDirectory = Directory.Exists(full) && new FileInfo(full).LinkTarget is null;
        if (isDirectory && !recursive && Directory.EnumerateFileSystemEntries(full).Any())
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, $"'{target.Value.Relative}' is not empty; delete it recursively to remove its contents.",
                new Dictionary<string, string> { ["reason"] = "directory_not_empty" });
        }

        var affected = documents.OpenDocuments.Where(d => d.Id.Path.IsWithin(target.Value.Relative, root.Rules)).ToList();
        var dirty = affected.Where(d => d.Document.IsDirty).Select(d => d.Id.ToString()).ToList();
        if (dirty.Count > 0)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, $"Unsaved changes in {string.Join(", ", dirty)}; save or discard them first.",
                new Dictionary<string, string> { ["reason"] = "unsaved_changes", ["documents"] = string.Join('\n', dirty) });
        }

        var deleted = Try(() =>
        {
            if (isDirectory)
            {
                Directory.Delete(full, recursive);
            }
            else
            {
                File.Delete(full);
            }
        });
        if (!deleted.IsSuccess)
        {
            return deleted;
        }

        foreach (var document in affected)
        {
            // Reject: a document edited after the check stays open (its unsaved text is the only copy now).
            documents.Close(document.Id, DirtyClosePolicy.Reject);
        }

        return deleted;
    }

    /// <summary>
    /// True when removing or moving the entry at <paramref name="path"/> would take repository history with it: the
    /// workspace root, or a directory whose subtree holds a `.git` directory. Links are not followed.
    /// </summary>
    public OperationResult<bool> HoldsRepositoryHistory(string path)
    {
        var target = root.ResolveEntry(path);
        if (!target.IsSuccess)
        {
            return OperationResult<bool>.Failure(target.Error);
        }

        if (target.Value.Relative.IsRoot)
        {
            return OperationResult<bool>.Success(true);
        }

        var full = target.Value.Absolute.Value;
        if (!Directory.Exists(full) || new FileInfo(full).LinkTarget is not null)
        {
            return OperationResult<bool>.Success(false);
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return OperationResult<bool>.Success(Directory.EnumerateDirectories(full, "*", options).Any(d => WorkspacePath.IsGitMetadataName(Path.GetFileName(d))));
    }

    private static void CopyEntry(string source, string target)
    {
        var link = new FileInfo(source).LinkTarget;
        if (link is not null)
        {
            if (Directory.Exists(source))
            {
                Directory.CreateSymbolicLink(target, link);
            }
            else
            {
                File.CreateSymbolicLink(target, link);
            }

            return;
        }

        if (!Directory.Exists(source))
        {
            File.Copy(source, target);
            return;
        }

        Directory.CreateDirectory(target);
        foreach (var child in Directory.EnumerateFileSystemEntries(source))
        {
            CopyEntry(child, Path.Combine(target, Path.GetFileName(child)));
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path) && new FileInfo(path).LinkTarget is null)
            {
                Directory.Delete(path, recursive: true);
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: the temporary copy is hidden and named uniquely; the original failure is what gets reported.
        }
    }

    private static void MoveEntry(string source, string target, bool isDirectory, bool overwrite)
    {
        // A link to a directory is renamed as a directory entry too: File.Move refuses anything that resolves to
        // a directory, while the underlying rename moves the link itself, never what it points at.
        if (isDirectory || Directory.Exists(source))
        {
            Directory.Move(source, target);
        }
        else
        {
            File.Move(source, target, overwrite);
        }
    }

    private WorkspacePath Rebase(WorkspacePath path, WorkspacePath from, WorkspacePath to)
    {
        var suffix = path.Segments.Skip(from.Segments.Count).ToArray();
        return suffix.Length == 0 ? to : to.Combine(string.Join('/', suffix), root.Rules);
    }

    private static OperationResult<Unit> Try(Action action)
    {
        try
        {
            action();
            return OperationResult.Success(Unit.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationResult<Unit>.Failure(OperationError.FromException(exception));
        }
    }

    /// <summary>Null when every existing ancestor of <paramref name="path"/> is a directory.</summary>
    private OperationError? CheckAncestors(WorkspacePath path)
    {
        for (var ancestor = path.Parent; !ancestor.IsRoot; ancestor = ancestor.Parent)
        {
            var full = root.Path.Append(ancestor).Value;
            if (Directory.Exists(full))
            {
                return null;
            }

            if (File.Exists(full))
            {
                return new OperationError(ErrorCodes.InvalidArgument, $"'{ancestor}' is a file, so nothing can be placed inside it.");
            }
        }

        return null;
    }

    /// <summary>Resolves a path that must not exist yet and must not be the root.</summary>
    private OperationResult<ResolvedPath> ResolveNew(string path)
    {
        var resolved = root.Resolve(path);
        if (!resolved.IsSuccess)
        {
            return resolved;
        }

        if (resolved.Value.Relative.IsRoot)
        {
            return OperationResult<ResolvedPath>.Failure(ErrorCodes.InvalidArgument, "The workspace root cannot be created or replaced.");
        }

        if (resolved.Value.Relative.GitMetadataProblem() is { } gitProblem)
        {
            return OperationResult<ResolvedPath>.Failure(gitProblem);
        }

        if (resolved.Value.Exists)
        {
            return OperationResult<ResolvedPath>.Failure(ErrorCodes.AlreadyExists, $"'{resolved.Value.Relative}' already exists.");
        }

        var parentProblem = CheckAncestors(resolved.Value.Relative);
        return parentProblem is null ? resolved : OperationResult<ResolvedPath>.Failure(parentProblem);
    }

    private OperationResult<FileEntry> Run(ResolvedPath target, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationResult<FileEntry>.Failure(exception is IOException && File.Exists(target.Absolute.Value)
                ? new OperationError(ErrorCodes.AlreadyExists, $"'{target.Relative}' already exists.")
                : OperationError.FromException(exception));
        }

        return _metadata.GetMetadata(target.Relative.Value);
    }
}
