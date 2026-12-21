using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Core.Search;

/// <summary>
/// Ranks file paths against a file-name query. Shared by <see cref="WorkspaceSearch.FindFiles"/> (which walks the
/// workspace) and by in-memory file listings (which filter a list collected once), so both give the same matches,
/// order and truncation.
/// </summary>
public static class FileNameRanking
{
    /// <summary>
    /// Matches <paramref name="files"/> in enumeration order, ranked exact, then prefix, then substring. Each tier keeps
    /// at most <paramref name="maxResults"/> matches; <see cref="FileNameSearchResult.Truncated"/> is set when more
    /// files matched than are returned. A query containing '/' matches the full path, otherwise the file name.
    /// </summary>
    public static OperationResult<FileNameSearchResult> Rank(IEnumerable<WorkspacePath> files, FileNameQuery query, int maxResults, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(query);
        var invalid = TextSearchValidation.ValidatePattern(query.Text);
        if (invalid is not null || maxResults < 1)
        {
            return OperationResult<FileNameSearchResult>.Failure(ErrorCodes.InvalidArgument, invalid ?? "The result limit must be positive.");
        }

        var comparison = query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var byPath = query.Text.Contains('/', StringComparison.Ordinal);
        var tiers = new[] { new List<FileNameMatch>(), new List<FileNameMatch>(), new List<FileNameMatch>() };
        var total = 0;
        var scanned = 0;
        try
        {
            foreach (var path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;
                var candidate = byPath ? path.Value : path.Name;
                FileNameMatchKind? kind = candidate.Equals(query.Text, comparison) ? FileNameMatchKind.Exact
                    : candidate.StartsWith(query.Text, comparison) ? FileNameMatchKind.Prefix
                    : candidate.Contains(query.Text, comparison) ? FileNameMatchKind.Substring
                    : null;
                if (kind is { } matched)
                {
                    total++;
                    var tier = tiers[(int)matched];
                    if (tier.Count < maxResults)
                    {
                        tier.Add(new FileNameMatch(path, matched));
                    }
                }
            }
        }
        catch (OperationCanceledException exception)
        {
            return OperationResult<FileNameSearchResult>.Failure(OperationError.FromException(exception));
        }

        var matches = tiers.SelectMany(t => t).Take(maxResults).ToList();
        return OperationResult.Success(new FileNameSearchResult(matches, total > matches.Count, scanned));
    }
}
