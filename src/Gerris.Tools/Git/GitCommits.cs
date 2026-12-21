using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>
/// Creates commits from the index (git-commit(1)). The commit contains exactly what is staged: stage the wanted paths
/// with <see cref="GitIndex.StageAsync"/> first. Hooks run as usual; nothing is amended and no verification is skipped.
/// </summary>
public static class GitCommits
{
    /// <summary>Longest accepted message, in UTF-16 code units. The message travels as one argument, so it is bounded.</summary>
    public const int MaxMessageChars = 64 * 1024;

    /// <summary>Detail <c>reason</c> when Git has no author or committer identity to record.</summary>
    public const string IdentityMissingReason = "identity_missing";

    /// <summary>Detail <c>reason</c> when nothing is staged.</summary>
    public const string NothingStagedReason = "nothing_staged";

    private static readonly string[] IdentityMissingMessages =
    [
        "Please tell me who you are",
        "unable to auto-detect email address",
        "empty ident name",
    ];

    /// <summary>
    /// Records a commit of the staged changes with <paramref name="message"/> verbatim (no comment stripping, no trailing
    /// whitespace cleanup) and returns the new commit's full hash. Failures: an empty, NUL-containing or oversized message
    /// (<see cref="ErrorCodes.InvalidArgument"/>, <see cref="ErrorCodes.LimitExceeded"/>); nothing staged
    /// (<see cref="ErrorCodes.InvalidState"/>, reason <see cref="NothingStagedReason"/>); no identity configured
    /// (<see cref="ErrorCodes.InvalidState"/>, reason <see cref="IdentityMissingReason"/>, with the setting to add).
    /// </summary>
    /// <param name="workTree">The work tree root from <see cref="GitRepository.TopLevel"/>.</param>
    public static async Task<OperationResult<string>> CreateAsync(
        GitCli git,
        string workTree,
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrEmpty(workTree);
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(message))
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, "The commit message is empty.");
        }

        if (message.Contains('\0'))
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, "The commit message must not contain NUL.");
        }

        if (message.Length > MaxMessageChars)
        {
            return OperationResult<string>.Failure(
                ErrorCodes.LimitExceeded,
                $"The commit message is longer than {MaxMessageChars} characters.");
        }

        // diff --quiet exits 0 when the index matches HEAD (or the empty tree before the first commit), 1 when it differs.
        var staged = await git.RunAsync(["diff", "--cached", "--quiet"], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!staged.IsSuccess)
        {
            return OperationResult<string>.Failure(staged.Error);
        }

        if (staged.Value.ExitCode == 0)
        {
            return OperationResult<string>.Failure(
                ErrorCodes.InvalidState,
                "Nothing is staged, so there is nothing to commit. Stage changes first.",
                new Dictionary<string, string> { ["reason"] = NothingStagedReason });
        }

        if (staged.Value.ExitCode != 1)
        {
            return OperationResult<string>.Failure(staged.Value.ToError());
        }

        // --cleanup=verbatim: git keeps the message exactly as given, so a leading '#' or '-' is content.
        var commit = await git.RunAsync(
            ["commit", "--cleanup=verbatim", "-m", message],
            workTree,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!commit.IsSuccess)
        {
            return OperationResult<string>.Failure(commit.Error);
        }

        if (commit.Value.ExitCode != 0)
        {
            return IdentityMissingMessages.Any(m => commit.Value.StandardError.Contains(m, StringComparison.Ordinal))
                ? OperationResult<string>.Failure(
                    ErrorCodes.InvalidState,
                    "Git has no author identity for this repository. Set it with `git config user.name \"Your Name\"` and `git config user.email you@example.com`, then commit again.",
                    new Dictionary<string, string> { ["reason"] = IdentityMissingReason })
                : OperationResult<string>.Failure(commit.Value.ToError());
        }

        var head = await git.RunAsync(["rev-parse", "--verify", "HEAD^{commit}"], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!head.IsSuccess)
        {
            return OperationResult<string>.Failure(head.Error);
        }

        if (head.Value.OutputTruncated)
        {
            return OperationResult<string>.Failure(ErrorCodes.LimitExceeded, "Git's answer for the new commit is too large to read.");
        }

        return head.Value.ExitCode == 0
            ? OperationResult.Success(head.Value.StandardOutput.Trim())
            : OperationResult<string>.Failure(head.Value.ToError());
    }
}
