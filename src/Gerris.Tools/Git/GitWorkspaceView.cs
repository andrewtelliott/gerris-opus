using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>Status of a workspace, with paths relative to the workspace and every entry in it.</summary>
public sealed record GitWorkspaceStatus(GitBranchStatus Branch, IReadOnlyList<GitStatusEntry> Entries);

/// <summary>Changed files of a workspace, relative to it.</summary>
public sealed record GitWorkspaceChangedFiles(IReadOnlyList<GitChangedFile> Files);

/// <summary>
/// Git queries and mutations for a workspace that may sit below its repository's top level. Git names paths from the top
/// level; these results name them relative to the workspace, and leave out anything outside it.
/// </summary>
/// <remarks>
/// Diffs and changed files take the workspace as their pathspec, so Git itself does not list files outside it. Patch text
/// keeps repository-relative headers (see <see cref="GitDiff"/>); callers must not present it as workspace-relative.
/// A listing or patch that Git output cannot carry in full fails with <see cref="ErrorCodes.LimitExceeded"/>: a cut listing
/// would look complete.
/// </remarks>
public static class GitWorkspaceView
{
    /// <summary>Detail <c>reason</c> of an <see cref="ErrorCodes.InvalidState"/> failure: the index holds staged paths outside the workspace.</summary>
    public const string StagedOutsideReason = "staged_outside_workspace";

    /// <summary>
    /// Status of the workspace at <paramref name="workTree"/>; <paramref name="prefix"/> is <see cref="GitRepository.WorkspacePrefix"/>.
    /// Status runs the clean filters of the work tree, so an untrusted workspace with repository-defined filters is refused
    /// with <see cref="ErrorCodes.PermissionDenied"/> (see <see cref="GitHooks.RequireTrustAsync"/>).
    /// </summary>
    public static async Task<OperationResult<GitWorkspaceStatus>> StatusAsync(
        GitCli git,
        string workTree,
        string? prefix,
        bool trusted,
        CancellationToken cancellationToken = default)
    {
        var gate = await GitHooks.RequireTrustAsync(git, workTree, trusted, GitTrustedOperation.WorkingTree, cancellationToken).ConfigureAwait(false);
        if (!gate.IsSuccess)
        {
            return OperationResult<GitWorkspaceStatus>.Failure(gate.Error);
        }

        var status = await ReadStatusAsync(git, workTree, cancellationToken).ConfigureAwait(false);
        if (!status.IsSuccess)
        {
            return OperationResult<GitWorkspaceStatus>.Failure(status.Error);
        }

        var entries = new List<GitStatusEntry>();
        foreach (var entry in status.Value.Entries)
        {
            var path = ToWorkspace(entry.Path, prefix);
            if (path is not null)
            {
                entries.Add(entry with { Path = path, OriginalPath = ToWorkspace(entry.OriginalPath, prefix) });
            }
        }

        return OperationResult.Success(new GitWorkspaceStatus(status.Value.Branch, entries));
    }

    /// <summary>
    /// Patch of the workspace (<paramref name="paths"/> are workspace-relative pathspecs; the whole workspace when null).
    /// The unstaged scope compares the work tree and so runs its clean filters: an untrusted workspace is refused for it
    /// with <see cref="ErrorCodes.PermissionDenied"/>. Fails with <see cref="ErrorCodes.LimitExceeded"/> when the patch
    /// exceeds Git output limits.
    /// </summary>
    public static async Task<OperationResult<GitPatch>> PatchAsync(
        GitCli git,
        string workTree,
        GitDiffScope scope,
        string? revision,
        IReadOnlyList<string>? paths,
        bool trusted,
        CancellationToken cancellationToken = default)
    {
        if (scope == GitDiffScope.Unstaged)
        {
            var gate = await GitHooks.RequireTrustAsync(git, workTree, trusted, GitTrustedOperation.WorkingTree, cancellationToken).ConfigureAwait(false);
            if (!gate.IsSuccess)
            {
                return OperationResult<GitPatch>.Failure(gate.Error);
            }
        }

        var patch = await GitDiff.PatchAsync(git, workTree, scope, revision, paths ?? ["."], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!patch.IsSuccess)
        {
            return OperationResult<GitPatch>.Failure(patch.Error);
        }

        return patch.Value.Truncated ? OutputTooLarge<GitPatch>("The patch") : patch;
    }

    /// <summary>Changed files of the workspace with workspace-relative paths.</summary>
    public static async Task<OperationResult<GitWorkspaceChangedFiles>> ChangedFilesAsync(
        GitCli git,
        string workTree,
        string? prefix,
        GitDiffScope scope,
        string? revision,
        bool trusted,
        CancellationToken cancellationToken = default)
    {
        if (scope == GitDiffScope.Unstaged)
        {
            var gate = await GitHooks.RequireTrustAsync(git, workTree, trusted, GitTrustedOperation.WorkingTree, cancellationToken).ConfigureAwait(false);
            if (!gate.IsSuccess)
            {
                return OperationResult<GitWorkspaceChangedFiles>.Failure(gate.Error);
            }
        }

        var changed = await GitDiff.ChangedFilesAsync(git, workTree, scope, revision, ["."], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!changed.IsSuccess)
        {
            return OperationResult<GitWorkspaceChangedFiles>.Failure(changed.Error);
        }

        if (changed.Value.Truncated)
        {
            return OutputTooLarge<GitWorkspaceChangedFiles>("The list of changed files");
        }

        var files = new List<GitChangedFile>();
        foreach (var file in changed.Value.Files)
        {
            var path = ToWorkspace(file.Path, prefix);
            if (path is not null)
            {
                files.Add(file with { Path = path, OriginalPath = ToWorkspace(file.OriginalPath, prefix) });
            }
        }

        return OperationResult.Success(new GitWorkspaceChangedFiles(files));
    }

    /// <summary>
    /// Creates a commit from the index. Refused with <see cref="ErrorCodes.InvalidState"/> (reason
    /// <see cref="StagedOutsideReason"/>) when the index holds a staged path outside the workspace, either as the path or as
    /// the source of a rename, because the commit would include it.
    /// </summary>
    public static async Task<OperationResult<string>> CommitAsync(
        GitCli git,
        string workTree,
        string? prefix,
        string message,
        bool trusted,
        CancellationToken cancellationToken = default)
    {
        var gate = await GitHooks.RequireTrustAsync(git, workTree, trusted, GitTrustedOperation.Commit, cancellationToken).ConfigureAwait(false);
        if (!gate.IsSuccess)
        {
            return OperationResult<string>.Failure(gate.Error);
        }

        var status = await ReadStatusAsync(git, workTree, cancellationToken).ConfigureAwait(false);
        if (!status.IsSuccess)
        {
            return OperationResult<string>.Failure(status.Error);
        }

        foreach (var entry in status.Value.Entries)
        {
            if (entry.IsStaged && (ToWorkspace(entry.Path, prefix) is null || (entry.OriginalPath is not null && ToWorkspace(entry.OriginalPath, prefix) is null)))
            {
                return OperationResult<string>.Failure(
                    ErrorCodes.InvalidState,
                    "The index holds staged paths outside the workspace. Unstage them before committing.",
                    new Dictionary<string, string> { ["reason"] = StagedOutsideReason });
            }
        }

        return await GitCommits.CreateAsync(git, workTree, message, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Maps a repository-relative path to the workspace. Returns null for a path outside the workspace and for null input.
    /// </summary>
    public static string? ToWorkspace(string? repositoryPath, string? prefix)
    {
        if (repositoryPath is null)
        {
            return null;
        }

        if (string.IsNullOrEmpty(prefix))
        {
            return repositoryPath;
        }

        return repositoryPath.StartsWith(prefix, StringComparison.Ordinal) ? repositoryPath[prefix.Length..] : null;
    }

    private static OperationResult<T> OutputTooLarge<T>(string what) =>
        OperationResult<T>.Failure(
            ErrorCodes.LimitExceeded,
            $"{what} is larger than {GitCli.DefaultMaxOutputChars} characters; narrow the request.");

    private static async Task<OperationResult<GitStatus>> ReadStatusAsync(GitCli git, string workTree, CancellationToken cancellationToken)
    {
        // Status must not refresh .git/index: the Git panel watches that file, so a rewrite would refresh it again.
        var output = await git.RunAsync(["--no-optional-locks", .. GitStatusParser.StatusArguments], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!output.IsSuccess)
        {
            return OperationResult<GitStatus>.Failure(output.Error);
        }

        if (output.Value.ExitCode != 0)
        {
            return OperationResult<GitStatus>.Failure(output.Value.ToError());
        }

        return output.Value.OutputTruncated
            ? OutputTooLarge<GitStatus>("The status")
            : GitStatusParser.Parse(output.Value.StandardOutput);
    }
}
