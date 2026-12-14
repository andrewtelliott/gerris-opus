using System.Text;
using System.Text.RegularExpressions;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Search;

/// <param name="MatchCase">False: case-insensitive (literal: ordinal simple case mapping; regex: invariant culture).</param>
/// <param name="IsRegex">
/// Treat <paramref name="Pattern"/> as a .NET regular expression. Line semantics follow VS Code: a pattern whose
/// source contains a literal line feed or the escapes <c>\n</c>, <c>\r</c> or <c>\W</c> is multiline and is matched
/// against the whole text (<c>^</c>/<c>$</c> then anchor at LF only, as in .NET). Every other pattern is matched line
/// by line against each line's content without its terminator, so <c>^</c> and <c>$</c> anchor at CRLF, LF and CR
/// line boundaries alike and no match (<c>.</c>, <c>\s+</c>, <c>[^x]*</c>) ever contains or crosses a terminator.
/// </param>
public sealed record SearchQuery(string Pattern, bool MatchCase = false, bool IsRegex = false);

/// <param name="Range">UTF-16 offsets into the searched snapshot.</param>
/// <param name="Line">Zero-based line of the match start.</param>
public readonly record struct SearchMatch(TextRange Range, int Line);

/// <param name="Truncated">More matches exist beyond the requested maximum.</param>
public sealed record SearchResult(IReadOnlyList<SearchMatch> Matches, bool Truncated);

/// <summary>One proposed replacement: the matched range (snapshot coordinates), its text now, and its text after.</summary>
public sealed record ReplacementItem(TextRange Range, int Line, string OriginalText, string NewText);

/// <param name="Truncated">More matches exist beyond the requested maximum (only the listed ones would be replaced).</param>
public sealed record ReplacementPreview(IReadOnlyList<ReplacementItem> Items, bool Truncated)
{
    /// <summary>The replacements as one non-overlapping edit batch in snapshot coordinates.</summary>
    public IReadOnlyList<Documents.TextEdit> ToEdits() => [.. Items.Select(i => new Documents.TextEdit(i.Range, i.NewText))];
}

/// <summary>Convenience entry: compile <see cref="SearchQuery"/> once and search one snapshot.</summary>
public static class TextSearch
{
    public const int DefaultMaxMatches = 10_000;

    public static OperationResult<SearchResult> FindAll(TextSnapshot text, SearchQuery query, int maxMatches = DefaultMaxMatches, CancellationToken cancellationToken = default, TimeSpan? regexTimeout = null)
    {
        var pattern = SearchPattern.Create(query, regexTimeout);
        return pattern.IsSuccess ? pattern.Value.FindAll(text, maxMatches, cancellationToken) : OperationResult<SearchResult>.Failure(pattern.Error);
    }
}

/// <summary>
/// A validated, compiled search query, reusable across documents. Literal search runs over an immutable snapshot
/// without materializing it: each piece-tree segment is searched in place and a small boundary window catches matches
/// spanning segments; comparison is ordinal (no Unicode normalization: "é" does not match "e" + U+0301) and patterns
/// must be well-formed UTF-16, so a match never starts or ends inside a surrogate pair. Regex search prefers the
/// linear-time <see cref="RegexOptions.NonBacktracking"/> engine; patterns it cannot run (backreferences, lookarounds,
/// atomic groups) use the backtracking engine bounded by a match timeout. Regex matches are widened to whole
/// surrogate pairs. Regex patterns run line by line unless their source is multiline (see <see cref="SearchQuery"/>).
/// Matches are non-overlapping, in document order.
/// </summary>
public sealed class SearchPattern
{
    public static readonly TimeSpan DefaultRegexTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Regex search needs contiguous text; beyond this many characters use literal search.</summary>
    public const int MaxRegexTextLength = 64 * 1024 * 1024;

    private readonly Regex? _regex;

    /// <summary>The regex may match line terminators, so it is run against the whole text instead of line by line.</summary>
    private readonly bool _multiline;

    private SearchPattern(SearchQuery query, Regex? regex)
    {
        Query = query;
        _regex = regex;
        _multiline = regex is not null && IsMultilineSource(query.Pattern);
    }

    public SearchQuery Query { get; }

    /// <summary>True when the regex runs on the linear-time engine (no timeout can be hit).</summary>
    public bool IsLinearTime => _regex is null || (_regex.Options & RegexOptions.NonBacktracking) != 0;

    public static OperationResult<SearchPattern> Create(SearchQuery query, TimeSpan? regexTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        var invalid = TextSearchValidation.ValidatePattern(query.Pattern);
        if (invalid is not null)
        {
            return OperationResult<SearchPattern>.Failure(ErrorCodes.InvalidArgument, invalid);
        }

        if (!query.IsRegex)
        {
            return OperationResult.Success(new SearchPattern(query, null));
        }

        var options = RegexOptions.CultureInvariant | RegexOptions.Multiline | (query.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
        var timeout = regexTimeout ?? DefaultRegexTimeout;
        try
        {
            try
            {
                return OperationResult.Success(new SearchPattern(query, new Regex(query.Pattern, options | RegexOptions.NonBacktracking, timeout)));
            }
            catch (NotSupportedException)
            {
                return OperationResult.Success(new SearchPattern(query, new Regex(query.Pattern, options, timeout)));
            }
        }
        catch (ArgumentException exception)
        {
            return OperationResult<SearchPattern>.Failure(ErrorCodes.InvalidArgument, $"Invalid regular expression: {exception.Message}");
        }
    }

    /// <summary>
    /// What replacing every match with <paramref name="replacement"/> would produce, without changing anything. Literal
    /// queries insert <paramref name="replacement"/> verbatim; regex queries apply .NET substitutions ($1, ${name}, $0, $$).
    /// </summary>
    public OperationResult<ReplacementPreview> PreviewReplace(TextSnapshot text, string replacement, int maxMatches = TextSearch.DefaultMaxMatches, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(replacement);
        if (_regex is null)
        {
            var found = FindAll(text, maxMatches, cancellationToken);
            return found.IsSuccess
                ? OperationResult.Success(new ReplacementPreview([.. found.Value.Matches.Select(m => new ReplacementItem(m.Range, m.Line, text.GetText(m.Range), replacement))], found.Value.Truncated))
                : OperationResult<ReplacementPreview>.Failure(found.Error);
        }

        if (maxMatches < 1)
        {
            return OperationResult<ReplacementPreview>.Failure(ErrorCodes.InvalidArgument, "The match limit must be positive.");
        }

        if (text.Length > MaxRegexTextLength)
        {
            return OperationResult<ReplacementPreview>.Failure(ErrorCodes.LimitExceeded,
                $"Regular expression replace is limited to {MaxRegexTextLength} characters; this document has {text.Length}.");
        }

        try
        {
            var input = text.GetText();
            var items = new List<ReplacementItem>();
            var nextAllowed = 0;
            var line = 0;
            for (var segmentStart = 0; segmentStart >= 0; line++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var segmentEnd = SegmentEnd(input, segmentStart, out var nextSegment);

                // Match(input, start, length) sees only that slice (anchors and lookarounds included) but reports
                // indexes in input coordinates, so no per-line string is allocated.
                for (var match = _regex.Match(input, segmentStart, segmentEnd - segmentStart); match.Success; match = match.NextMatch())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (start, end) = WidenToSurrogatePairs(input, match.Index, match.Index + match.Length);
                    if (start < nextAllowed && end > start)
                    {
                        continue;
                    }

                    if (items.Count == maxMatches)
                    {
                        return OperationResult.Success(new ReplacementPreview(items, Truncated: true));
                    }

                    items.Add(new ReplacementItem(TextRange.FromStartLength(start, end - start), _multiline ? text.GetLineIndex(start) : line, input[start..end], match.Result(replacement)));
                    nextAllowed = end;
                }

                segmentStart = nextSegment;
            }

            return OperationResult.Success(new ReplacementPreview(items, Truncated: false));
        }
        catch (Exception exception) when (exception is OperationCanceledException or RegexMatchTimeoutException)
        {
            return OperationResult<ReplacementPreview>.Failure(OperationError.FromException(exception));
        }
    }

    public OperationResult<SearchResult> FindAll(TextSnapshot text, int maxMatches = TextSearch.DefaultMaxMatches, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (maxMatches < 1)
        {
            return OperationResult<SearchResult>.Failure(ErrorCodes.InvalidArgument, "The match limit must be positive.");
        }

        try
        {
            return _regex is null ? FindLiteral(text, maxMatches, cancellationToken) : FindRegex(_regex, text, maxMatches, cancellationToken);
        }
        catch (Exception exception) when (exception is OperationCanceledException or RegexMatchTimeoutException)
        {
            return OperationResult<SearchResult>.Failure(OperationError.FromException(exception));
        }
    }

    /// <summary>
    /// VS Code's rule (<c>isMultilineRegexSource</c>): the source contains a literal line feed, or one of the escapes
    /// <c>\n</c>, <c>\r</c>, <c>\W</c>. An escaped backslash consumes its partner, so <c>\\n</c> does not count.
    /// </summary>
    internal static bool IsMultilineSource(string pattern)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\n')
            {
                return true;
            }

            if (pattern[i] == '\\' && ++i < pattern.Length && pattern[i] is 'n' or 'r' or 'W')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// End of the regex input slice that starts at <paramref name="start"/>: the whole text for a multiline pattern,
    /// otherwise the current line's content (CRLF, LF and CR all end a line, as in <see cref="TextSnapshot"/>).
    /// <paramref name="next"/> is the start of the following slice, or -1 after the last one; a text ending in a
    /// terminator has a final empty line, which is searched too (<c>^</c> and <c>$</c> match there).
    /// </summary>
    private int SegmentEnd(string input, int start, out int next)
    {
        var offset = _multiline ? -1 : input.AsSpan(start).IndexOfAny('\r', '\n');
        if (offset < 0)
        {
            next = -1;
            return input.Length;
        }

        var end = start + offset;
        next = end + (input[end] == '\r' && end + 1 < input.Length && input[end + 1] == '\n' ? 2 : 1);
        return end;
    }

    private OperationResult<SearchResult> FindRegex(Regex regex, TextSnapshot text, int maxMatches, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (text.Length > MaxRegexTextLength)
        {
            return OperationResult<SearchResult>.Failure(ErrorCodes.LimitExceeded,
                $"Regular expression search is limited to {MaxRegexTextLength} characters; this document has {text.Length}. Use a literal search.");
        }

        var input = text.GetText();
        var matches = new List<SearchMatch>();
        var nextAllowed = 0;
        var line = 0;
        for (var segmentStart = 0; segmentStart >= 0; line++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segmentEnd = SegmentEnd(input, segmentStart, out var nextSegment);
            foreach (var match in regex.EnumerateMatches(input.AsSpan(segmentStart, segmentEnd - segmentStart)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (start, end) = WidenToSurrogatePairs(input, segmentStart + match.Index, segmentStart + match.Index + match.Length);
                if (start < nextAllowed && end > start)
                {
                    continue; // widening made it a duplicate of the previous match
                }

                if (matches.Count == maxMatches)
                {
                    return Truncated(matches);
                }

                matches.Add(new SearchMatch(TextRange.FromStartLength(start, end - start), _multiline ? text.GetLineIndex(start) : line));
                nextAllowed = end;
            }

            segmentStart = nextSegment;
        }

        return OperationResult.Success(new SearchResult(matches, Truncated: false));
    }

    private OperationResult<SearchResult> FindLiteral(TextSnapshot text, int maxMatches, CancellationToken cancellationToken)
    {
        var pattern = Query.Pattern;
        var comparison = Query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = new List<SearchMatch>();
        var carry = new StringBuilder(pattern.Length);
        var carryStart = 0;
        var segmentStart = 0;
        var nextAllowed = 0;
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

        return OperationResult.Success(new SearchResult(matches, Truncated: false));
    }

    /// <summary>A regex match may cut a surrogate pair (".") — widen it to whole pairs so edits keep text well-formed.</summary>
    private static (int Start, int End) WidenToSurrogatePairs(string input, int start, int end)
    {
        if (start > 0 && start < input.Length && char.IsLowSurrogate(input[start]) && char.IsHighSurrogate(input[start - 1]))
        {
            start--;
        }

        if (end > 0 && end < input.Length && char.IsHighSurrogate(input[end - 1]) && char.IsLowSurrogate(input[end]))
        {
            end++;
        }

        return (start, end);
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

internal static class TextSearchValidation
{
    /// <summary>Null when <paramref name="pattern"/> is non-empty, well-formed UTF-16.</summary>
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
}
