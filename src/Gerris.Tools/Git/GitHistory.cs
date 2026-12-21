using System.Globalization;
using Gerris.Core.Results;

namespace Gerris.Tools.Git;

/// <summary>Who wrote or committed a commit, and when, with the zone offset Git recorded.</summary>
public sealed record GitSignature(string Name, string Email, DateTimeOffset Date);

/// <summary>One commit from <c>git log</c>. <see cref="Hash"/> and <see cref="Parents"/> are full hashes, newest first in history.</summary>
/// <param name="Message">The full message as stored, without the final newline.</param>
public sealed record GitCommitInfo(
    string Hash,
    IReadOnlyList<string> Parents,
    GitSignature Author,
    GitSignature Committer,
    string Subject,
    string Message);

/// <summary>
/// One page of history. <see cref="HasMore"/> is true when older commits exist after the last one in <see cref="Commits"/>;
/// request the next page with <c>skip</c> = skip + <see cref="Commits"/>.Count.
/// </summary>
public sealed record GitHistoryPage(IReadOnlyList<GitCommitInfo> Commits, bool HasMore);

/// <summary>Reads commit history with git-log(1). Pages are bounded; each commit is read from NUL-separated fields.</summary>
public static class GitHistory
{
    /// <summary>Most commits one page returns.</summary>
    public const int MaxPageSize = 200;

    /// <summary>Detail <c>reason</c> of an <see cref="ErrorCodes.NotFound"/> failure for an unknown revision.</summary>
    public const string InvalidRevisionReason = "invalid_revision";

    // One NUL after each field; with -z git also ends every commit with a NUL, so each commit is exactly FieldCount tokens.
    private const string Format = "%H%x00%P%x00%an%x00%ae%x00%aI%x00%cn%x00%ce%x00%cI%x00%s%x00%B";
    private const int FieldCount = 10;

    /// <summary>
    /// Reads up to <paramref name="limit"/> commits reachable from <paramref name="revision"/> (HEAD when null), newest first,
    /// skipping the first <paramref name="skip"/>. A repository with no commits has an empty history. Failures:
    /// <see cref="ErrorCodes.InvalidArgument"/> for a revision starting with '-' or a page size outside 1..<see cref="MaxPageSize"/>;
    /// <see cref="ErrorCodes.NotFound"/> (reason <see cref="InvalidRevisionReason"/>) for a revision Git does not know.
    /// </summary>
    /// <param name="workTree">Any directory inside the repository; the work tree root from <see cref="GitRepository.TopLevel"/> works too.</param>
    /// <param name="maxOutputChars">
    /// Cap on the page's standard output. A page cut by the cap is never parsed: it fails with <see cref="ErrorCodes.LimitExceeded"/>,
    /// so no partial commit list can look complete.
    /// </param>
    public static async Task<OperationResult<GitHistoryPage>> ReadAsync(
        GitCli git,
        string workTree,
        string? revision,
        int skip,
        int limit,
        int maxOutputChars = GitCli.DefaultMaxOutputChars,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrEmpty(workTree);
        if (skip < 0)
        {
            return OperationResult<GitHistoryPage>.Failure(ErrorCodes.InvalidArgument, "The skip must not be negative.");
        }

        if (limit is < 1 or > MaxPageSize)
        {
            return OperationResult<GitHistoryPage>.Failure(ErrorCodes.InvalidArgument, $"The page size must be between 1 and {MaxPageSize}.");
        }

        if (revision is not null)
        {
            if (revision.Length == 0 || revision.Contains('\0'))
            {
                return OperationResult<GitHistoryPage>.Failure(ErrorCodes.InvalidArgument, "The revision must be non-empty and must not contain NUL.");
            }

            if (revision.StartsWith('-'))
            {
                return OperationResult<GitHistoryPage>.Failure(ErrorCodes.InvalidArgument, "A revision must not start with '-'.");
            }
        }

        if (revision is null)
        {
            // Before the first commit HEAD names nothing, and git log would fail; that is an empty history, not an error.
            var head = await git.RunAsync(["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], workTree, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!head.IsSuccess)
            {
                return OperationResult<GitHistoryPage>.Failure(head.Error);
            }

            if (head.Value.ExitCode == 1)
            {
                return OperationResult.Success(new GitHistoryPage([], false));
            }
        }

        // limit + 1 commits tell us whether another page exists without a second run.
        var arguments = new List<string>(6)
        {
            "log",
            "-z",
            "--format=" + Format,
            "--skip=" + skip.ToString(CultureInfo.InvariantCulture),
            "--max-count=" + (limit + 1).ToString(CultureInfo.InvariantCulture),
            revision ?? "HEAD",
            "--",
        };
        var output = await git.RunAsync(arguments, workTree, maxOutputChars, cancellationToken).ConfigureAwait(false);
        if (!output.IsSuccess)
        {
            return OperationResult<GitHistoryPage>.Failure(output.Error);
        }

        if (output.Value.ExitCode != 0)
        {
            return output.Value.StandardError.Contains("bad revision", StringComparison.Ordinal)
                || output.Value.StandardError.Contains("unknown revision", StringComparison.Ordinal)
                || output.Value.StandardError.Contains("ambiguous argument", StringComparison.Ordinal)
                ? OperationResult<GitHistoryPage>.Failure(
                    ErrorCodes.NotFound,
                    $"'{revision}' is not a known revision.",
                    new Dictionary<string, string> { ["reason"] = InvalidRevisionReason })
                : OperationResult<GitHistoryPage>.Failure(output.Value.ToError());
        }

        if (output.Value.OutputTruncated)
        {
            return OperationResult<GitHistoryPage>.Failure(ErrorCodes.LimitExceeded, "The history page is too large to read.");
        }

        return Parse(output.Value.StandardOutput, limit);
    }

    private static OperationResult<GitHistoryPage> Parse(string output, int limit)
    {
        var fields = output.Split('\0');
        var commits = new List<GitCommitInfo>(Math.Min(limit, MaxPageSize));
        var hasMore = false;
        for (var index = 0; index + FieldCount <= fields.Length; index += FieldCount)
        {
            if (commits.Count == limit)
            {
                hasMore = true;
                break;
            }

            var author = ParseSignature(fields, index + 2);
            var committer = ParseSignature(fields, index + 5);
            if (author is null || committer is null)
            {
                return OperationResult<GitHistoryPage>.Failure(ErrorCodes.ProviderFailure, "Git returned a commit date that cannot be read.");
            }

            var parents = fields[index + 1].Length == 0 ? Array.Empty<string>() : fields[index + 1].Split(' ');
            commits.Add(new GitCommitInfo(
                fields[index],
                parents,
                author,
                committer,
                fields[index + 8],
                fields[index + 9].TrimEnd('\n')));
        }

        return OperationResult.Success(new GitHistoryPage(commits, hasMore));
    }

    private static GitSignature? ParseSignature(string[] fields, int index) =>
        DateTimeOffset.TryParse(fields[index + 2], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? new GitSignature(fields[index], fields[index + 1], date)
            : null;
}
