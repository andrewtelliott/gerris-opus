using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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

/// <summary>How a breakpoint is drawn. The caller picks one per line: disabled over unverified over conditional.</summary>
internal enum BreakpointLook
{
    /// <summary>Enabled, and verified by the running session or no session is running.</summary>
    Verified,

    /// <summary>Enabled, but the running session did not verify it.</summary>
    Unverified,

    /// <summary>Kept but not sent to the adapter.</summary>
    Disabled,

    /// <summary>Has a condition, hit condition or log message.</summary>
    Conditional,
}

/// <summary>One marker drawn in the gutter: the first document line (0-based) of the visual line it sits on, that line's top inside the margin, and the breakpoint look (for breakpoints).</summary>
internal readonly record struct MarkerGlyph(int Line, double Top, MarkerKind Kind, BreakpointLook Look);

/// <summary>
/// The gutter column for breakpoint and diagnostic markers. A marker is a zero-length segment at the start of its
/// line in a <see cref="TextSegmentCollection{T}"/>, so it moves with the text when the document changes and the
/// markers of the viewport are found by offset range. Nothing exists per line: the markers of the visible lines are
/// drawn in <see cref="Render"/>. Markers belong to the shown document and are dropped when it is replaced.
/// </summary>
internal sealed class MarkerMargin : AbstractMargin
{
    private static readonly IBrush BreakpointBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE5, 0x14, 0x00));
    private static readonly IBrush DisabledBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x8C));
    private static readonly IBrush ConditionMarkBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly IBrush ErrorBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xD1, 0x34, 0x38));
    private static readonly IBrush WarningBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xC1, 0x9C, 0x00));
    private static readonly IBrush InformationBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x1A, 0x85, 0xFF));
    private static readonly IPen UnverifiedPen = new Pen(BreakpointBrush, 1.5);

    private readonly TextSegmentCollection<Marker> _markers = new();
    private readonly List<MarkerGlyph> _glyphs = [];
    private readonly List<(int From, int To)> _removed = [];

    /// <summary>A left press on the column, with the 0-based line under the pointer. The press is handled.</summary>
    public event Action<int>? LineClicked;

    /// <summary>After every document change, once the markers have moved with the text. Raised even with no markers, so a deletion of the last one is seen.</summary>
    public event Action? Edited;

    /// <summary>
    /// Replaces all markers of <paramref name="kind"/> with one per line in <paramref name="lines"/> (0-based;
    /// lines outside the document are ignored). Markers of other kinds stay. Breakpoints use <see cref="ReplaceBreakpoints"/>.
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
                    _markers.Add(new Marker(kind, BreakpointLook.Verified, line) { StartOffset = document.GetLineByNumber(line + 1).Offset });
                }
            }
        }

        InvalidateVisual();
    }

    /// <summary>
    /// Replaces all breakpoint markers with one per (0-based line, look) pair; lines outside the document are
    /// ignored and the first entry wins for a repeated line. Each marker remembers its line as its origin, which
    /// <see cref="BreakpointMoves"/> compares against after edits.
    /// </summary>
    public void ReplaceBreakpoints(IEnumerable<(int Line, BreakpointLook Look)> breakpoints)
    {
        ArgumentNullException.ThrowIfNull(breakpoints);
        foreach (var marker in _markers.Where(marker => marker.Kind == MarkerKind.Breakpoint).ToList())
        {
            _markers.Remove(marker);
        }

        _removed.Clear();
        if (Document is { } document)
        {
            var placed = new HashSet<int>();
            foreach (var (line, look) in breakpoints)
            {
                if (line >= 0 && line < document.LineCount && placed.Add(line))
                {
                    _markers.Add(new Marker(MarkerKind.Breakpoint, look, line) { StartOffset = document.GetLineByNumber(line + 1).Offset });
                }
            }
        }

        InvalidateVisual();
    }

    /// <summary>
    /// The breakpoint markers that moved since they were placed, as (line when placed, line now), 0-based; a
    /// marker whose line was deleted is (line when placed, -1). Reading consumes the deletions: the caller
    /// reconciles, then calls <see cref="ReplaceBreakpoints"/>, which places every marker again.
    /// </summary>
    public IReadOnlyList<(int From, int To)> BreakpointMoves()
    {
        var moves = new List<(int From, int To)>(_removed);
        _removed.Clear();
        if (Document is { } document)
        {
            foreach (var marker in _markers)
            {
                if (marker.Kind == MarkerKind.Breakpoint)
                {
                    var line = document.GetLineByOffset(marker.StartOffset).LineNumber - 1;
                    if (line != marker.Origin)
                    {
                        moves.Add((marker.Origin, line));
                    }
                }
            }
        }

        return moves;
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
            var look = BreakpointLook.Verified;
            var diagnostic = MarkerKind.Breakpoint;
            for (; next < visible.Count && visible[next].StartOffset <= end; next++)
            {
                var kind = visible[next].Kind;
                if (kind == MarkerKind.Breakpoint && !breakpoint)
                {
                    breakpoint = true;
                    look = visible[next].Look;
                }

                diagnostic = kind > diagnostic ? kind : diagnostic;
            }

            var number = line.FirstDocumentLine.LineNumber - 1;
            var top = line.VisualTop - view.VerticalOffset;
            if (breakpoint)
            {
                _glyphs.Add(new MarkerGlyph(number, top, MarkerKind.Breakpoint, look));
            }

            if (diagnostic != MarkerKind.Breakpoint)
            {
                _glyphs.Add(new MarkerGlyph(number, top, diagnostic, BreakpointLook.Verified));
            }
        }

        return _glyphs;
    }

    /// <summary>Breakpoints are discs in the left half of the column, diagnostics squares in the right half.</summary>
    public override void Render(DrawingContext context)
    {
        // A transparent fill keeps the whole column hit-testable, so a press on an empty line still reaches LineClicked.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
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
                var center = new Point(unit * 1.5, y);
                switch (glyph.Look)
                {
                    case BreakpointLook.Unverified:
                        context.DrawEllipse(null, UnverifiedPen, center, unit - 0.75, unit - 0.75);
                        break;
                    case BreakpointLook.Disabled:
                        context.DrawEllipse(DisabledBrush, null, center, unit, unit);
                        break;
                    case BreakpointLook.Conditional:
                        context.DrawEllipse(BreakpointBrush, null, center, unit, unit);
                        context.DrawEllipse(ConditionMarkBrush, null, center, unit * 0.35, unit * 0.35);
                        break;
                    default:
                        context.DrawEllipse(BreakpointBrush, null, center, unit, unit);
                        break;
                }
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

    /// <summary>A left press on the column reports the line under the pointer and is handled.</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || TextView is not { VisualLinesValid: true } view)
        {
            return;
        }

        var visual = view.GetVisualLineFromVisualTop(e.GetPosition(this).Y + view.VerticalOffset);
        if (visual is null)
        {
            return;
        }

        e.Handled = true;
        LineClicked?.Invoke(visual.FirstDocumentLine.LineNumber - 1);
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
        _removed.Clear();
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
                if (marker.Kind == MarkerKind.Breakpoint)
                {
                    _removed.Add((marker.Origin, -1));
                }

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

        Edited?.Invoke();
    }

    private sealed class Marker(MarkerKind kind, BreakpointLook look, int origin) : TextSegment
    {
        public MarkerKind Kind { get; } = kind;

        public BreakpointLook Look { get; } = look;

        /// <summary>The 0-based line the marker was placed on.</summary>
        public int Origin { get; } = origin;
    }
}
