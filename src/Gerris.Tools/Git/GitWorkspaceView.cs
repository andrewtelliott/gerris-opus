using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>Status of a workspace, with paths relative to the workspace and at most <see cref="GitWorkspaceView.MaxStatusEntries"/> entries.</summary>
/// <param name="Truncated">More entries exist than <see cref="Entries"/> carries.</param>
public sealed record GitWorkspaceStatus(GitBranchStatus Branch, IReadOnlyList<GitStatusEntry> Entries, bool Truncated);

/// <summary>Changed files of a workspace, relative to it, at most <see cref="GitWorkspaceView.MaxChangedFiles"/>.</summary>
public sealed record GitWorkspaceChangedFiles(IReadOnlyList<GitChangedFile> Files, bool Truncated);

/// <summary>
/// Git queries and mutations for a workspace that may sit below its repository's top level. Git names paths from the top
/// level; these results name them relative to the workspace, and leave out anything outside it.
/// </summary>
/// <remarks>
/// Diffs and changed files take the workspace as their pathspec, so Git itself does not list files outside it. Patch text
/// keeps repository-relative headers (see <see cref="GitDiff"/>); callers must not present it as workspace-relative.
/// </remarks>
public static class GitWorkspaceView
{
    /// <summary>Most status entries one result carries; more are reported through <see cref="GitWorkspaceStatus.Truncated"/>.</summary>
    public const int MaxStatusEntries = 300;

    /// <summary>Most changed files one result carries.</summary>
    public const int MaxChangedFiles = 300;

    /// <summary>Largest patch text, in UTF-16 code units, that one result carries.</summary>
    public const int MaxPatchChars = 24 * 1024;

    /// <summary>Detail <c>reason</c> of an <see cref="ErrorCodes.InvalidState"/> failure: the index holds staged paths outside the workspace.</summary>
    public const string StagedOutsideReason = "staged_outside_workspace";

    /// <summary>Status of the workspace at <paramref name="workTree"/>; <paramref name="prefix"/> is <see cref="GitRepository.WorkspacePrefix"/>.</summary>
    public static async Task<OperationResult<GitWorkspaceStatus>> StatusAsync(
        GitCli git,
        string workTree,
        string? prefix,
        CancellationToken cancellationToken = default)
    {
        var status = await ReadStatusAsync(git, workTree, cancellationToken).ConfigureAwait(false);
        if (!status.IsSuccess)
        {
            return OperationResult<GitWorkspaceStatus>.Failure(status.Error);
        }

        var entries = new List<GitStatusEntry>();
        var truncated = false;
        foreach (var entry in status.Value.Entries)
        {
            var path = ToWorkspace(entry.Path, prefix);
            if (path is null)
            {
                continue;
            }

            if (entries.Count == MaxStatusEntries)
            {
                truncated = true;
                break;
            }

            entries.Add(entry with { Path = path, OriginalPath = ToWorkspace(entry.OriginalPath, prefix) });
        }

        return OperationResult.Success(new GitWorkspaceStatus(status.Value.Branch, entries, truncated));
    }

    /// <summary>
    /// Patch of the workspace (<paramref name="paths"/> are workspace-relative pathspecs; the whole workspace when null),
    /// bounded by <see cref="MaxPatchChars"/>.
    /// </summary>
    public static Task<OperationResult<GitPatch>> PatchAsync(
        GitCli git,
        string workTree,
        GitDiffScope scope,
        string? revision,
        IReadOnlyList<string>? paths,
        CancellationToken cancellationToken = default) =>
        GitDiff.PatchAsync(git, workTree, scope, revision, paths ?? ["."], MaxPatchChars, cancellationToken);

    /// <summary>Changed files of the workspace with workspace-relative paths, at most <see cref="MaxChangedFiles"/>.</summary>
    public static async Task<OperationResult<GitWorkspaceChangedFiles>> ChangedFilesAsync(
        GitCli git,
        string workTree,
        string? prefix,
        GitDiffScope scope,
        string? revision,
        CancellationToken cancellationToken = default)
    {
        var changed = await GitDiff.ChangedFilesAsync(git, workTree, scope, revision, ["."], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!changed.IsSuccess)
        {
            return OperationResult<GitWorkspaceChangedFiles>.Failure(changed.Error);
        }

        var files = new List<GitChangedFile>();
        var truncated = changed.Value.Truncated;
        foreach (var file in changed.Value.Files)
        {
            var path = ToWorkspace(file.Path, prefix);
            if (path is null)
            {
                continue;
            }

            if (files.Count == MaxChangedFiles)
            {
                truncated = true;
                break;
            }

            files.Add(file with { Path = path, OriginalPath = ToWorkspace(file.OriginalPath, prefix) });
        }

        return OperationResult.Success(new GitWorkspaceChangedFiles(files, truncated));
    }

    /// <summary>
    /// Creates a commit from the index. Refused with <see cref="ErrorCodes.InvalidState"/> (reason
    /// <see cref="StagedOutsideReason"/>) when the index holds a staged path outside the workspace, because the commit would
    /// include it.
    /// </summary>
    public static async Task<OperationResult<string>> CommitAsync(
        GitCli git,
        string workTree,
        string? prefix,
        string message,
        CancellationToken cancellationToken = default)
    {
        var status = await ReadStatusAsync(git, workTree, cancellationToken).ConfigureAwait(false);
        if (!status.IsSuccess)
        {
            return OperationResult<string>.Failure(status.Error);
        }

        foreach (var entry in status.Value.Entries)
        {
            if (entry.IsStaged && ToWorkspace(entry.Path, prefix) is null)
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

    private static async Task<OperationResult<GitStatus>> ReadStatusAsync(GitCli git, string workTree, CancellationToken cancellationToken)
    {
        // --no-optional-locks: status must not rewrite .git/index, or the panel's index watch would refresh forever.
        var output = await git.RunAsync(["--no-optional-locks", .. GitStatusParser.StatusArguments], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!output.IsSuccess)
        {
            return OperationResult<GitStatus>.Failure(output.Error);
        }

        if (output.Value.ExitCode != 0)
        {
            return OperationResult<GitStatus>.Failure(output.Value.ToError());
        }

        return GitStatusParser.Parse(output.Value.StandardOutput);
    }
}
