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
    /// </summary>
    public OperationResult<FileEntry> Move(string source, string destination, bool overwrite = false)
    {
        var from = root.ResolveEntry(source);
        if (!from.IsSuccess)
        {
            return OperationResult<FileEntry>.Failure(from.Error);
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

        var rules = root.Rules;
        var sameEntry = rules.SameFile(from.Value.Relative, to.Value.Relative);
        if (sameEntry && from.Value.Relative.Value == to.Value.Relative.Value)
        {
            return new WorkspaceFiles(root).GetMetadata(to.Value.Relative.Value);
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
        return moved.IsSuccess ? new WorkspaceFiles(root).GetMetadata(to.Value.Relative.Value) : OperationResult<FileEntry>.Failure(moved.Error);
    }

    private static void MoveEntry(string source, string target, bool isDirectory, bool overwrite)
    {
        if (isDirectory)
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

        return new WorkspaceFiles(root).GetMetadata(target.Relative.Value);
    }
}
