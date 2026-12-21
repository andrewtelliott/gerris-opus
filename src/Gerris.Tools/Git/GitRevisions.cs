using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>
/// Turns a user revision into exactly one commit hash. Ranges (<c>A..B</c>, <c>A...B</c>), exclusions (<c>^A</c>) and
/// multi-commit forms (<c>A^@</c>, <c>A^!</c>) name several commits, so they are rejected rather than expanded.
/// </summary>
public static class GitRevisions
{
    /// <summary>Detail <c>reason</c> of an <see cref="ErrorCodes.InvalidArgument"/> failure for a revision naming several commits.</summary>
    public const string RangeNotAllowedReason = "range_not_allowed";

    /// <summary>Detail <c>reason</c> of an <see cref="ErrorCodes.NotFound"/> failure for a revision Git does not know.</summary>
    public const string UnknownRevisionReason = "invalid_revision";

    /// <summary>
    /// Resolves <paramref name="revision"/> to the full hash of one commit. Failures: <see cref="ErrorCodes.InvalidArgument"/>
    /// (reason <see cref="RangeNotAllowedReason"/>) for a range, an exclusion or any other form naming several commits, or
    /// for an empty, NUL-containing or '-'-prefixed revision; <see cref="ErrorCodes.NotFound"/> (reason
    /// <see cref="UnknownRevisionReason"/>) for a revision that names no commit.
    /// </summary>
    public static async Task<OperationResult<string>> ResolveCommitAsync(
        GitCli git,
        string workingDirectory,
        string revision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrEmpty(workingDirectory);
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.Length == 0 || revision[0] == '-' || revision.Contains('\0'))
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, "The revision must not be empty, start with '-' or contain NUL.");
        }

        if (revision[0] == '^' || revision.Contains("..", StringComparison.Ordinal) || revision.Contains("^!", StringComparison.Ordinal) || revision.Contains("^@", StringComparison.Ordinal))
        {
            return Range(revision);
        }

        var resolved = await git.RunAsync(["rev-parse", "--verify", "--quiet", revision + "^{commit}"], workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!resolved.IsSuccess)
        {
            return OperationResult<string>.Failure(resolved.Error);
        }

        if (resolved.Value.ExitCode != 0)
        {
            return OperationResult<string>.Failure(
                ErrorCodes.NotFound,
                $"'{revision}' is not a known commit.",
                new Dictionary<string, string> { ["reason"] = UnknownRevisionReason });
        }

        var hash = resolved.Value.StandardOutput.Trim();
        return hash.Length > 0
            ? OperationResult.Success(hash)
            : OperationResult<string>.Failure(ErrorCodes.ProviderFailure, "Git returned no commit for the revision.");
    }

    private static OperationResult<string> Range(string revision) =>
        OperationResult<string>.Failure(
            ErrorCodes.InvalidArgument,
            $"'{revision}' names more than one commit. Give a single commit.",
            new Dictionary<string, string> { ["reason"] = RangeNotAllowedReason });
}
