using System.Text;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Search;

/// <param name="MatchCase">False: ordinal case-insensitive (simple case mapping, culture-independent, length-preserving).</param>
public sealed record SearchQuery(string Pattern, bool MatchCase = false);

/// <param name="Range">UTF-16 offsets into the searched snapshot.</param>
/// <param name="Line">Zero-based line of the match start.</param>
public readonly record struct SearchMatch(TextRange Range, int Line);

/// <param name="Truncated">More matches exist beyond the requested maximum.</param>
public sealed record SearchResult(IReadOnlyList<SearchMatch> Matches, bool Truncated);

/// <summary>
/// Searches one immutable snapshot without materializing it: each piece-tree segment is searched in place and a small
/// boundary window catches matches spanning segments. Matches are non-overlapping, in document order. Comparison is
/// ordinal (no Unicode normalization: "é" does not match "e" + U+0301); patterns must be non-empty, well-formed UTF-16,
/// so a match can never start or end inside a surrogate pair.
/// </summary>
public static class TextSearch
{
    public const int DefaultMaxMatches = 10_000;

    public static OperationResult<SearchResult> FindAll(TextSnapshot text, SearchQuery query, int maxMatches = DefaultMaxMatches, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(query);
        var invalid = ValidatePattern(query.Pattern);
        if (invalid is not null)
        {
            return OperationResult<SearchResult>.Failure(ErrorCodes.InvalidArgument, invalid);
        }

        if (maxMatches < 1)
        {
            return OperationResult<SearchResult>.Failure(ErrorCodes.InvalidArgument, "The match limit must be positive.");
        }

        var pattern = query.Pattern;
        var comparison = query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = new List<SearchMatch>();
        var carry = new StringBuilder(pattern.Length);
        var carryStart = 0;
        var segmentStart = 0;
        var nextAllowed = 0;
        try
        {
            foreach (var segment in text.EnumerateSegments(0, text.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var span = segment.Span;

                // Matches that start in the carried tail of earlier segments and end in this one.
                if (carry.Length > 0)
                {
                    var head = span[..Math.Min(pattern.Length - 1, span.Length)];
                    var window = string.Concat(carry.ToString(), head);
                    for (var from = 0; from < carry.Length;)
                    {
                        var found = window.AsSpan(from).IndexOf(pattern, comparison);
                        if (found < 0 || from + found >= carry.Length)
                        {
                            break;
                        }

                        var start = carryStart + from + found;
                        if (start >= nextAllowed)
                        {
                            if (Add(text, matches, start, pattern.Length, maxMatches))
                            {
                                return Truncated(matches);
                            }

                            nextAllowed = start + pattern.Length;
                        }

                        from += found + 1;
                    }
                }

                // Matches entirely inside this segment.
                for (var from = Math.Max(0, nextAllowed - segmentStart); from <= span.Length - pattern.Length;)
                {
                    var found = span[from..].IndexOf(pattern, comparison);
                    if (found < 0)
                    {
                        break;
                    }

                    var start = segmentStart + from + found;
                    if (Add(text, matches, start, pattern.Length, maxMatches))
                    {
                        return Truncated(matches);
                    }

                    nextAllowed = start + pattern.Length;
                    from += found + pattern.Length;
                }

                // Keep the last (pattern length - 1) characters for the next boundary.
                var keep = pattern.Length - 1;
                if (span.Length >= keep)
                {
                    carry.Clear().Append(span[^keep..]);
                    carryStart = segmentStart + span.Length - keep;
                }
                else
                {
                    carry.Append(span);
                    if (carry.Length > keep)
                    {
                        carry.Remove(0, carry.Length - keep);
                    }

                    carryStart = segmentStart + span.Length - carry.Length;
                }

                segmentStart += span.Length;
            }
        }
        catch (OperationCanceledException exception)
        {
            return OperationResult<SearchResult>.Failure(OperationError.FromException(exception));
        }

        return OperationResult.Success(new SearchResult(matches, Truncated: false));
    }

    /// <summary>Null when <paramref name="pattern"/> is a usable literal pattern.</summary>
    internal static string? ValidatePattern(string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return "The search pattern must not be empty.";
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            if (char.IsHighSurrogate(pattern[i]) && i + 1 < pattern.Length && char.IsLowSurrogate(pattern[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(pattern[i]))
            {
                return "The search pattern contains an unpaired surrogate.";
            }
        }

        return null;
    }

    /// <summary>Adds a match; true when the limit is exceeded (the match is then not added).</summary>
    private static bool Add(TextSnapshot text, List<SearchMatch> matches, int start, int length, int maxMatches)
    {
        if (matches.Count == maxMatches)
        {
            return true;
        }

        matches.Add(new SearchMatch(TextRange.FromStartLength(start, length), text.GetLineIndex(start)));
        return false;
    }

    private static OperationResult<SearchResult> Truncated(List<SearchMatch> matches) =>
        OperationResult.Success(new SearchResult(matches, Truncated: true));
}
