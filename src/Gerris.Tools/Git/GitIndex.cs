using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>
/// Stages and unstages selected paths (git-add(1), git-reset(1)). Each path is passed as a literal pathspec, so names
/// with '*', '[' or spaces match only themselves. Only the named paths change; everything else in the index and the
/// working tree stays as it was.
/// </summary>
public static class GitIndex
{
    /// <summary>Most paths one call accepts.</summary>
    public const int MaxPaths = 10_000;

    /// <summary>Detail <c>reason</c> of a <see cref="ErrorCodes.NotFound"/> failure for a path Git does not know.</summary>
    public const string PathNotFoundReason = "path_not_found";

    private const string LiteralMagic = ":(literal)";
    private const string NoMatchMessage = "did not match any files";

    /// <summary>
    /// Stages the current state of each path: modified, new and deleted files alike. Failures:
    /// <see cref="ErrorCodes.InvalidArgument"/> for an empty selection, an empty path or a path containing NUL;
    /// <see cref="ErrorCodes.LimitExceeded"/> above <see cref="MaxPaths"/>; <see cref="ErrorCodes.NotFound"/> (reason
    /// <see cref="PathNotFoundReason"/>) for a path that is neither tracked nor present.
    /// </summary>
    /// <param name="workTree">The work tree root from <see cref="GitRepository.TopLevel"/>.</param>
    public static Task<OperationResult<Unit>> StageAsync(
        GitCli git,
        string workTree,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default) =>
        RunAsync(git, workTree, ["add", "--"], paths, cancellationToken);

    /// <summary>
    /// Removes the named paths from the index and leaves the working tree and other staged changes untouched. Works before
    /// the first commit too. Failures are the same validation errors as <see cref="StageAsync"/>.
    /// </summary>
    /// <param name="workTree">The work tree root from <see cref="GitRepository.TopLevel"/>.</param>
    public static Task<OperationResult<Unit>> UnstageAsync(
        GitCli git,
        string workTree,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default) =>
        RunAsync(git, workTree, ["reset", "--quiet", "--"], paths, cancellationToken);

    private static async Task<OperationResult<Unit>> RunAsync(
        GitCli git,
        string workTree,
        string[] command,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrEmpty(workTree);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, "Select at least one path.");
        }

        if (paths.Count > MaxPaths)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.LimitExceeded, $"At most {MaxPaths} paths can be selected at once.");
        }

        var arguments = new List<string>(command.Length + paths.Count);
        arguments.AddRange(command);
        foreach (var path in paths)
        {
            if (path.Length == 0 || path.Contains('\0'))
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, "A path must be non-empty and must not contain NUL.");
            }

            arguments.Add(LiteralMagic + path);
        }

        var output = await git.RunAsync(arguments, workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!output.IsSuccess)
        {
            return OperationResult<Unit>.Failure(output.Error);
        }

        if (output.Value.ExitCode == 0)
        {
            return OperationResult.Success();
        }

        return output.Value.StandardError.Contains(NoMatchMessage, StringComparison.Ordinal)
            ? OperationResult<Unit>.Failure(
                ErrorCodes.NotFound,
                "A selected path is neither tracked nor present in the working tree.",
                new Dictionary<string, string> { ["reason"] = PathNotFoundReason })
            : OperationResult<Unit>.Failure(output.Value.ToError());
    }
}
