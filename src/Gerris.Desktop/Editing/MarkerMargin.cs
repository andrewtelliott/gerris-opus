using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;

namespace Gerris.Desktop.Editing;

/// <summary>What a gutter marker stands for. The diagnostic kinds are ordered by severity.</summary>
internal enum MarkerKind
{
    Breakpoint,
    Information,
    Warning,
    Error,
}

/// <summary>One marker drawn in the gutter: the first document line (0-based) of the visual line it sits on and that line's top inside the margin.</summary>
internal readonly record struct MarkerGlyph(int Line, double Top, MarkerKind Kind);

/// <summary>
/// The gutter column for breakpoint and diagnostic markers. A marker is a zero-length segment at the start of its
/// line in a <see cref="TextSegmentCollection{T}"/>, so it moves with the text when the document changes and the
/// markers of the viewport are found by offset range. Nothing exists per line: the markers of the visible lines are
/// drawn in <see cref="Render"/>. Markers belong to the shown document and are dropped when it is replaced.
/// </summary>
internal sealed class MarkerMargin : AbstractMargin
{
    private static readonly IBrush BreakpointBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE5, 0x14, 0x00));
    private static readonly IBrush ErrorBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xD1, 0x34, 0x38));
    private static readonly IBrush WarningBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xC1, 0x9C, 0x00));
    private static readonly IBrush InformationBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x1A, 0x85, 0xFF));

    private readonly TextSegmentCollection<Marker> _markers = new();
    private readonly List<MarkerGlyph> _glyphs = [];

    /// <summary>
    /// Replaces all markers of <paramref name="kind"/> with one per line in <paramref name="lines"/> (0-based;
    /// lines outside the document are ignored). Markers of other kinds stay.
    /// </summary>
    public void Replace(MarkerKind kind, IEnumerable<int> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        foreach (var marker in _markers.Where(marker => marker.Kind == kind).ToList())
        {
            _markers.Remove(marker);
        }

        if (Document is { } document)
        {
            foreach (var line in lines.Distinct())
            {
                if (line >= 0 && line < document.LineCount)
                {
                    _markers.Add(new Marker(kind) { StartOffset = document.GetLineByNumber(line + 1).Offset });
                }
            }
        }

        InvalidateVisual();
    }

    /// <summary>
    /// The lines (0-based, ascending, each once) that carry a marker of <paramref name="kind"/> now, after every
    /// edit so far. A marker whose line was deleted is gone; one whose line was joined to the line before is on that line.
    /// </summary>
    public IReadOnlyList<int> Lines(MarkerKind kind)
    {
        var lines = new List<int>();
        if (Document is { } document)
        {
            foreach (var marker in _markers)
            {
                if (marker.Kind == kind)
                {
                    var line = document.GetLineByOffset(marker.StartOffset).LineNumber - 1;
                    if (lines.Count == 0 || lines[^1] != line)
                    {
                        lines.Add(line);
                    }
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// What <see cref="Render"/> draws: for each visual line of the viewport that has markers, a breakpoint glyph
    /// and its most severe diagnostic. Markers inside a folded region show on the fold's line. Only the markers in
    /// the viewport's offset range are looked at. The list is reused by the next call.
    /// </summary>
    public IReadOnlyList<MarkerGlyph> VisibleGlyphs()
    {
        _glyphs.Clear();
        if (TextView is not { VisualLinesValid: true } view || _markers.Count == 0 || view.VisualLines.Count == 0)
        {
            return _glyphs;
        }

        var lines = view.VisualLines;
        var first = lines[0].FirstDocumentLine.Offset;
        var visible = _markers.FindOverlappingSegments(first, lines[^1].LastDocumentLine.EndOffset - first);
        var next = 0;
        foreach (var line in lines)
        {
            var end = line.LastDocumentLine.EndOffset;
            var breakpoint = false;
            var diagnostic = MarkerKind.Breakpoint;
            for (; next < visible.Count && visible[next].StartOffset <= end; next++)
            {
                var kind = visible[next].Kind;
                breakpoint |= kind == MarkerKind.Breakpoint;
                diagnostic = kind > diagnostic ? kind : diagnostic;
            }

            var number = line.FirstDocumentLine.LineNumber - 1;
            var top = line.VisualTop - view.VerticalOffset;
            if (breakpoint)
            {
                _glyphs.Add(new MarkerGlyph(number, top, MarkerKind.Breakpoint));
            }

            if (diagnostic != MarkerKind.Breakpoint)
            {
                _glyphs.Add(new MarkerGlyph(number, top, diagnostic));
            }
        }

        return _glyphs;
    }

    /// <summary>Breakpoints are discs in the left half of the column, diagnostics squares in the right half.</summary>
    public override void Render(DrawingContext context)
    {
        var glyphs = VisibleGlyphs();
        if (glyphs.Count == 0)
        {
            return;
        }

        var width = Bounds.Width;
        var unit = width / 5;
        var middle = TextView.DefaultLineHeight / 2;
        foreach (var glyph in glyphs)
        {
            var y = glyph.Top + middle;
            if (glyph.Kind == MarkerKind.Breakpoint)
            {
                context.DrawEllipse(BreakpointBrush, null, new Point(unit * 1.5, y), unit, unit);
            }
            else
            {
                var brush = glyph.Kind switch
                {
                    MarkerKind.Error => ErrorBrush,
                    MarkerKind.Warning => WarningBrush,
                    _ => InformationBrush,
                };
                context.DrawRectangle(brush, null, new Rect(unit * 3.25, y - (unit * 0.75), unit * 1.5, unit * 1.5));
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Round(GetValue(TextBlock.FontSizeProperty) * 1.5), 0);

    protected override void OnDocumentChanged(TextDocument? oldDocument, TextDocument? newDocument)
    {
        if (oldDocument is not null)
        {
            oldDocument.Changing -= OnTextChanging;
            oldDocument.Changed -= OnTextChanged;
        }

        base.OnDocumentChanged(oldDocument, newDocument);
        _markers.Clear();
        if (newDocument is not null)
        {
            newDocument.Changing += OnTextChanging;
            newDocument.Changed += OnTextChanged;
        }

        InvalidateVisual();
    }

    /// <summary>
    /// Before text is removed, while the lines are still there: a marker goes away with its line, that is when the
    /// removal takes the line's whole text and one of the line breaks around it. Every other marker is kept and
    /// moved by <see cref="OnTextChanged"/>.
    /// </summary>
    private void OnTextChanging(object? sender, DocumentChangeEventArgs e)
    {
        if (e.RemovalLength == 0 || _markers.Count == 0 || sender is not TextDocument document)
        {
            return;
        }

        var end = e.Offset + e.RemovalLength;
        foreach (var marker in _markers.FindOverlappingSegments(e.Offset, e.RemovalLength))
        {
            var line = document.GetLineByOffset(marker.StartOffset);
            var takesText = e.Offset <= line.Offset && end >= line.EndOffset;
            var takesBreakBefore = e.Offset < line.Offset;
            var takesBreakAfter = line.DelimiterLength > 0 && end >= line.Offset + line.TotalLength;
            if (takesText && (takesBreakBefore || takesBreakAfter))
            {
                _markers.Remove(marker);
            }
        }
    }

    private void OnTextChanged(object? sender, DocumentChangeEventArgs e)
    {
        if (_markers.Count > 0)
        {
            _markers.UpdateOffsets(e);
            InvalidateVisual();
        }
    }

    private sealed class Marker(MarkerKind kind) : TextSegment
    {
        public MarkerKind Kind { get; } = kind;
    }
}
