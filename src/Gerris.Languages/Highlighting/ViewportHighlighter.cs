using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Highlighting;

/// <summary>
/// Highlights only the lines on screen plus a small margin (G-107). The query covers the visible range, so
/// offscreen lines are never queried. An edit changes the document version, so only the visible range is
/// re-queried. The full token list is never rebuilt.
/// </summary>
/// <remarks>
/// Requests are ordered by <see cref="Begin"/>: a request is stale once a later <see cref="Begin"/> has run,
/// and stale requests fail with <c>StaleVersion</c> and never update the cache.
/// </remarks>
public sealed class ViewportHighlighter(TreeSitterHighlighter highlighter)
{
    /// <summary>Lines queried above and below the viewport, so a small scroll needs no new query.</summary>
    public const int MarginLines = 2;

    /// <summary>
    /// Largest range one query covers, in characters. A minified line can be megabytes long, so the queried window is
    /// cut to this size around the viewport. Spans outside the window are not produced.
    /// </summary>
    public const int MaxQueryChars = 8 * 1024;

    private readonly Lock _gate = new();
    private long _generation;
    private DocumentVersion? _cachedVersion;
    private HighlightedText? _cached;

    /// <summary>Number of grammar queries this instance has run. Cache hits and stale requests do not count.</summary>
    public int QueryCount { get; private set; }

    /// <summary>Starts a new request. Every request started earlier is stale from now on.</summary>
    /// <returns>The token to pass to <see cref="Highlight"/>.</returns>
    public long Begin()
    {
        lock (_gate)
        {
            return ++_generation;
        }
    }

    /// <summary>
    /// Highlights <paramref name="viewport"/> of <paramref name="tree"/>, which must be the tree for <paramref name="version"/>.
    /// Reuses the cached result when the version is unchanged and the cached query covers the viewport.
    /// Returns spans clipped to the viewport.
    /// </summary>
    public OperationResult<HighlightedText> Highlight(long request, SyntaxTree tree, DocumentVersion version, TextRange viewport, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tree);
        var text = tree.Text;
        if (!viewport.FitsIn(text.Length))
        {
            return OperationResult<HighlightedText>.Failure(ErrorCodes.InvalidArgument, "The viewport is outside the text.");
        }

        var queried = ClampChars(WithMargin(text, viewport, MarginLines), viewport);
        lock (_gate)
        {
            if (request != _generation)
            {
                return Stale();
            }

            if (_cached is not null && _cachedVersion == version && _cached.Queried.Start <= viewport.Start && viewport.End <= _cached.Queried.End)
            {
                return OperationResult<HighlightedText>.Success(Clip(_cached, viewport));
            }

            QueryCount++;
        }

        var result = highlighter.Highlight(tree, queried, ct);
        if (!result.IsSuccess)
        {
            return result;
        }

        lock (_gate)
        {
            if (request != _generation)
            {
                return Stale();
            }

            _cachedVersion = version;
            _cached = result.Value;
            return OperationResult<HighlightedText>.Success(Clip(result.Value, viewport));
        }
    }

    /// <summary>Expands <paramref name="viewport"/> to whole lines, <paramref name="lines"/> beyond each edge, clamped to the text.</summary>
    internal static TextRange WithMargin(string text, TextRange viewport, int lines)
    {
        var start = LineStart(text, viewport.Start);
        for (var i = 0; i < lines && start > 0; i++)
        {
            start = LineStart(text, start - 1);
        }

        var end = LineEnd(text, viewport.End);
        for (var i = 0; i < lines && end < text.Length; i++)
        {
            end = LineEnd(text, end + 1);
        }

        return TextRange.FromBounds(start, end);
    }

    /// <summary>
    /// Cuts <paramref name="queried"/> to at most <see cref="MaxQueryChars"/>. The window keeps the viewport when the
    /// viewport fits, and starts at the viewport's first character when it does not.
    /// </summary>
    internal static TextRange ClampChars(TextRange queried, TextRange viewport)
    {
        if (viewport.Length >= MaxQueryChars)
        {
            return TextRange.FromStartLength(viewport.Start, MaxQueryChars);
        }

        if (queried.Length <= MaxQueryChars)
        {
            return queried;
        }

        var start = Math.Clamp(viewport.Start - ((MaxQueryChars - viewport.Length) / 2), queried.Start, queried.End - MaxQueryChars);
        return TextRange.FromStartLength(start, MaxQueryChars);
    }

    private static int LineStart(string text, int offset)
    {
        var newline = offset == 0 ? -1 : text.LastIndexOf('\n', offset - 1);
        return newline + 1;
    }

    private static int LineEnd(string text, int offset)
    {
        var newline = text.IndexOf('\n', offset);
        return newline < 0 ? text.Length : newline;
    }

    private static HighlightedText Clip(HighlightedText cached, TextRange viewport)
    {
        var spans = new List<DocumentHighlightSpan>();
        foreach (var span in cached.Spans)
        {
            var start = Math.Max(span.Start, viewport.Start);
            var end = Math.Min(span.Start + span.Length, viewport.End);
            if (start < end)
            {
                spans.Add(new DocumentHighlightSpan(start, end - start, span.Category));
            }
        }

        return new HighlightedText(cached.Queried, spans, cached.CapturesExamined);
    }

    private static OperationResult<HighlightedText> Stale() =>
        OperationResult<HighlightedText>.Failure(ErrorCodes.StaleVersion, "A newer highlight request superseded this one.");
}
