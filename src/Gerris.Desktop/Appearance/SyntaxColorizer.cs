using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Gerris.Languages.Highlighting;

namespace Gerris.Desktop.Appearance;

/// <summary>Supplies the highlight spans of one line, positioned relative to the start of that line.</summary>
internal delegate IReadOnlyList<HighlightSpan> LineSpans(DocumentLine line);

/// <summary>
/// Paints highlight spans with the brushes of a <see cref="SyntaxPalette"/>. A line's spans are requested once and kept
/// until the document's text changes, so changing the palette redraws the visible lines without requesting any span
/// again. Brushes are fixed per palette, so painting allocates nothing per span.
/// </summary>
internal sealed class SyntaxColorizer : DocumentColorizingTransformer
{
    /// <summary>Bound on cached lines; when reached the cache is dropped and the next paints ask again.</summary>
    public const int MaxCachedLines = 4096;

    private readonly Dictionary<int, IReadOnlyList<HighlightSpan>> _cache = new();
    private LineSpans _spans;
    private Action<VisualLineElement>[] _paint = [];

    public SyntaxColorizer(SyntaxPalette palette, LineSpans spans)
    {
        _spans = spans;
        SetPalette(palette);
    }

    public SyntaxPalette Palette { get; private set; } = null!;

    /// <summary>Replaces the colors. The caller redraws the view; no span is requested again.</summary>
    public void SetPalette(SyntaxPalette palette)
    {
        Palette = palette;
        var paint = new Action<VisualLineElement>[Enum.GetValues<HighlightCategory>().Length];
        foreach (var category in Enum.GetValues<HighlightCategory>())
        {
            var brush = palette.BrushOf(category);
            paint[(int)category] = element => element.TextRunProperties.SetForegroundBrush(brush);
        }

        _paint = paint;
    }

    /// <summary>Replaces the span source, and forgets the spans it gave before.</summary>
    public void SetSpans(LineSpans spans)
    {
        _spans = spans;
        _cache.Clear();
    }

    /// <summary>Forgets the cached spans; the next paint asks again. Called when the document's text changes.</summary>
    public void Invalidate() => _cache.Clear();

    protected override void ColorizeLine(DocumentLine line)
    {
        // A span can run past the line (a stale source, or a span from before an edit); clamp it, because painting
        // outside the line throws during rendering. line.Length excludes the line delimiter.
        foreach (var span in SpansOf(line))
        {
            var from = Math.Clamp(span.Start, 0, line.Length);
            var to = Math.Clamp(span.Start + span.Length, 0, line.Length);
            if (to > from)
            {
                ChangeLinePart(line.Offset + from, line.Offset + to, _paint[(int)span.Category]);
            }
        }
    }

    private IReadOnlyList<HighlightSpan> SpansOf(DocumentLine line)
    {
        if (_cache.TryGetValue(line.LineNumber, out var spans))
        {
            return spans;
        }

        if (_cache.Count >= MaxCachedLines)
        {
            _cache.Clear();
        }

        spans = _spans(line);
        _cache[line.LineNumber] = spans;
        return spans;
    }
}
