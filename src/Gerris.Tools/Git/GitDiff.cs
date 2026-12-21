using System.Globalization;
using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>What a diff compares: the index against HEAD, the working tree against the index, or a commit against its first parent.</summary>
public enum GitDiffScope
{
    /// <summary>Working tree against the index (<c>git diff</c>).</summary>
    Unstaged,

    /// <summary>Index against HEAD, or against the empty tree before the first commit (<c>git diff --cached</c>).</summary>
    Staged,

    /// <summary>One commit against its first parent, or against the empty tree for a root commit. Requires a revision.</summary>
    Commit,
}

/// <summary>
/// A unified diff. <see cref="Truncated"/> is set when output beyond the requested cap was dropped; the text then ends
/// where the cap fell, possibly mid-line.
/// </summary>
public sealed record GitPatch(string Text, bool Truncated);

/// <summary>
/// One path in a change list. <see cref="Path"/> is relative to the repository root with '/' separators, as Git stores
/// it. For renames and copies <see cref="OriginalPath"/> is the source path and <see cref="Similarity"/> the percentage
/// Git matched. Unmerged paths carry <see cref="GitFileState.Unmerged"/>.
/// </summary>
public sealed record GitChangedFile(GitFileState State, string Path, string? OriginalPath = null, int? Similarity = null);

/// <summary>
/// Changed paths in Git's order. When <see cref="Truncated"/> is set, paths beyond the cap were dropped and the list is
/// incomplete.
/// </summary>
public sealed record GitChangedFiles(IReadOnlyList<GitChangedFile> Files, bool Truncated);

/// <summary>
/// Diff and changed-file queries over one Git repository. Every query runs with external diff drivers, textconv and
/// colour disabled, renames detected, and <c>--literal-pathspecs</c> so that user paths only ever name paths, never
/// patterns. Paths are pathspecs relative to <c>workingDirectory</c>; the output paths are relative to the repository
/// root, as in <see cref="GitStatusEntry"/>. A revision must name exactly one commit: ranges and exclusions are
/// rejected (see <see cref="GitRevisions.ResolveCommitAsync"/>).
/// </summary>
public static class GitDiff
{
    private const string ReasonInvalidNameStatus = "invalid_name_status";

    /// <summary>
    /// The patch for <paramref name="scope"/>, optionally limited to <paramref name="paths"/>. A non-zero exit from git is
    /// <see cref="ErrorCodes.ProviderFailure"/> (see <see cref="GitOutput.ToError"/>).
    /// </summary>
    /// <param name="revision">The commit to diff; required for <see cref="GitDiffScope.Commit"/> and rejected otherwise.</param>
    /// <param name="paths">Literal paths relative to <paramref name="workingDirectory"/>; null or empty means all paths.</param>
    /// <param name="maxOutputChars">Patch text beyond this many UTF-16 code units is dropped and <see cref="GitPatch.Truncated"/> is set.</param>
    /// <returns><see cref="ErrorCodes.InvalidArgument"/> for a revision starting with '-' or a missing/unexpected revision, or for an empty or NUL-containing path.</returns>
    public static async Task<OperationResult<GitPatch>> PatchAsync(
        GitCli git,
        string workingDirectory,
        GitDiffScope scope,
        string? revision = null,
        IReadOnlyList<string>? paths = null,
        int maxOutputChars = GitCli.DefaultMaxOutputChars,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);

        var commit = await ResolveRevisionAsync(git, workingDirectory, scope, revision, cancellationToken).ConfigureAwait(false);
        if (!commit.IsSuccess)
        {
            return OperationResult<GitPatch>.Failure(commit.Error);
        }

        var arguments = BuildArguments(scope, commit.Value, paths, ["-p"]);
        if (!arguments.IsSuccess)
        {
            return OperationResult<GitPatch>.Failure(arguments.Error);
        }

        var run = await git.RunAsync(arguments.Value, workingDirectory, maxOutputChars, cancellationToken).ConfigureAwait(false);
        if (!run.IsSuccess)
        {
            return OperationResult<GitPatch>.Failure(run.Error);
        }

        return run.Value.ExitCode != 0
            ? OperationResult<GitPatch>.Failure(run.Value.ToError())
            : OperationResult.Success(new GitPatch(run.Value.StandardOutput, run.Value.OutputTruncated));
    }

    /// <summary>
    /// The changed paths for <paramref name="scope"/> with their change states, optionally limited to
    /// <paramref name="paths"/>. Arguments are validated as in <see cref="PatchAsync"/>.
    /// </summary>
    /// <param name="maxOutputChars">
    /// Name-list output beyond this many UTF-16 code units is dropped; the last path cut by the cap is dropped with it
    /// and <see cref="GitChangedFiles.Truncated"/> is set.
    /// </param>
    public static async Task<OperationResult<GitChangedFiles>> ChangedFilesAsync(
        GitCli git,
        string workingDirectory,
        GitDiffScope scope,
        string? revision = null,
        IReadOnlyList<string>? paths = null,
        int maxOutputChars = GitCli.DefaultMaxOutputChars,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);

        var commit = await ResolveRevisionAsync(git, workingDirectory, scope, revision, cancellationToken).ConfigureAwait(false);
        if (!commit.IsSuccess)
        {
            return OperationResult<GitChangedFiles>.Failure(commit.Error);
        }

        var arguments = BuildArguments(scope, commit.Value, paths, ["--name-status", "-z"]);
        if (!arguments.IsSuccess)
        {
            return OperationResult<GitChangedFiles>.Failure(arguments.Error);
        }

        var run = await git.RunAsync(arguments.Value, workingDirectory, maxOutputChars, cancellationToken).ConfigureAwait(false);
        if (!run.IsSuccess)
        {
            return OperationResult<GitChangedFiles>.Failure(run.Error);
        }

        if (run.Value.ExitCode != 0)
        {
            return OperationResult<GitChangedFiles>.Failure(run.Value.ToError());
        }

        return ParseNameStatus(run.Value.StandardOutput, run.Value.OutputTruncated);
    }

    private static async Task<OperationResult<string?>> ResolveRevisionAsync(
        GitCli git,
        string workingDirectory,
        GitDiffScope scope,
        string? revision,
        CancellationToken cancellationToken)
    {
        if (scope == GitDiffScope.Commit)
        {
            if (revision is null)
            {
                return OperationResult<string?>.Failure(ErrorCodes.InvalidArgument, "A commit diff needs a revision.");
            }
        }
        else if (revision is not null)
        {
            return OperationResult<string?>.Failure(ErrorCodes.InvalidArgument, "Only a commit diff takes a revision.");
        }

        if (revision is null)
        {
            return OperationResult.Success<string?>(null);
        }

        var commit = await GitRevisions.ResolveCommitAsync(git, workingDirectory, revision, cancellationToken).ConfigureAwait(false);
        return commit.IsSuccess
            ? OperationResult.Success<string?>(commit.Value)
            : OperationResult<string?>.Failure(commit.Error);
    }

    /// <param name="commit">The resolved full hash of the commit for <see cref="GitDiffScope.Commit"/>; null otherwise.</param>
    private static OperationResult<IReadOnlyList<string>> BuildArguments(GitDiffScope scope, string? commit, IReadOnlyList<string>? paths, string[] format)
    {
        if (paths is not null && paths.Any(path => path.Length == 0 || path.Contains('\0')))
        {
            return Invalid("A path must not be empty or contain NUL.");
        }

        var arguments = new List<string> { "--literal-pathspecs" };
        if (scope == GitDiffScope.Commit)
        {
            // show --first-parent compares a merge with its first parent and a root commit with the empty tree.
            arguments.AddRange(["show", "--format=", "--first-parent", "--no-notes", commit!]);
        }
        else
        {
            arguments.Add("diff");
            if (scope == GitDiffScope.Staged)
            {
                arguments.Add("--cached");
            }
        }

        arguments.AddRange(["--no-color", "--no-ext-diff", "--no-textconv", "-M"]);
        arguments.AddRange(format);
        arguments.Add("--");
        if (paths is not null)
        {
            arguments.AddRange(paths);
        }

        return OperationResult.Success<IReadOnlyList<string>>(arguments);
    }

    /// <summary>
    /// Parses <c>--name-status -z</c>: a status field, then one path, or two for renames and copies, each ending in NUL.
    /// Truncated output may end inside a record; that record is dropped. Anything else that does not parse is a
    /// <see cref="ErrorCodes.ProviderFailure"/>.
    /// </summary>
    private static OperationResult<GitChangedFiles> ParseNameStatus(string output, bool truncated)
    {
        var files = new List<GitChangedFile>();
        var position = 0;
        while (position < output.Length)
        {
            var record = TryReadRecord(output, ref position);
            if (record is null)
            {
                return truncated ? Done(files, true) : Malformed("unterminated record");
            }

            if (record.Length == 0)
            {
                return Malformed("empty status");
            }

            var letter = record[0];
            var similarity = (int?)null;
            var pathCount = 1;
            if (letter is 'R' or 'C')
            {
                if (record.Length < 2 || !int.TryParse(record.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var score) || score > 100)
                {
                    return Malformed("invalid status");
                }

                similarity = score;
                pathCount = 2;
            }

            var state = letter switch
            {
                'M' => GitFileState.Modified,
                'A' => GitFileState.Added,
                'D' => GitFileState.Deleted,
                'T' => GitFileState.TypeChanged,
                'U' => GitFileState.Unmerged,
                'R' => GitFileState.Renamed,
                'C' => GitFileState.Copied,
                _ => (GitFileState?)null,
            };
            if (state is null)
            {
                return Malformed("unknown status");
            }

            var paths = new string[pathCount];
            for (var i = 0; i < pathCount; i++)
            {
                var path = TryReadRecord(output, ref position);
                if (path is null)
                {
                    return truncated ? Done(files, true) : Malformed("unterminated record");
                }

                if (path.Length == 0)
                {
                    return Malformed("empty path");
                }

                paths[i] = path;
            }

            files.Add(pathCount == 2
                ? new GitChangedFile(state.Value, paths[1], paths[0], similarity)
                : new GitChangedFile(state.Value, paths[0]));
        }

        return Done(files, truncated);
    }

    /// <summary>Returns the NUL-terminated record at <paramref name="position"/>, or null when no terminator is left.</summary>
    private static string? TryReadRecord(string output, ref int position)
    {
        var end = output.IndexOf('\0', position);
        if (end < 0)
        {
            return null;
        }

        var record = output[position..end];
        position = end + 1;
        return record;
    }

    private static OperationResult<GitChangedFiles> Done(List<GitChangedFile> files, bool truncated) =>
        OperationResult.Success(new GitChangedFiles(files, truncated));

    private static OperationResult<IReadOnlyList<string>> Invalid(string message) =>
        OperationResult<IReadOnlyList<string>>.Failure(ErrorCodes.InvalidArgument, message);

    private static OperationResult<GitChangedFiles> Malformed(string problem) =>
        OperationResult<GitChangedFiles>.Failure(
            ErrorCodes.ProviderFailure,
            $"Git name-status output could not be parsed: {problem}.",
            new Dictionary<string, string> { ["reason"] = ReasonInvalidNameStatus });
}
