using System.Globalization;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Gerris.Core;
using Gerris.Core.Results;
using Gerris.Desktop.Editing;
using Gerris.Platform.Terminals;
using Gerris.Tools.Terminals;

namespace Gerris.Desktop.Terminals;

/// <summary>
/// Draws one terminal session's screen and sends the keyboard to it. The grid is fitted to the canvas: arranging the
/// canvas resizes the session. Output redraws are coalesced: a burst of output costs one repaint on the UI thread.
/// Each frame paints from the emulator snapshot in runs of same-styled text, not cell by cell.
/// </summary>
internal sealed class TerminalCanvas : Control
{
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private const double FontSize = 13;
    private const int TextStyles = (int)(TerminalCellStyle.Bold | TerminalCellStyle.Dim | TerminalCellStyle.Italic
        | TerminalCellStyle.Underline | TerminalCellStyle.Strikethrough);

    private readonly Typeface[] _typefaces =
    [
        new(Monospace),
        new(Monospace, FontStyle.Normal, FontWeight.Bold),
        new(Monospace, FontStyle.Italic),
        new(Monospace, FontStyle.Italic, FontWeight.Bold),
    ];

    private static readonly FontFamily Monospace = new("Menlo, Consolas, Courier New, monospace");

    private const string PasteStart = "\x1b[200~";
    private const string PasteEnd = "\x1b[201~";

    private readonly StringBuilder _run = new();
    private readonly ITextClipboard _clipboard;
    private TerminalSession? _session;
    private int _scrollOffset;
    private long _scrolledRows;
    private int _redrawQueued;
    private double _cellWidth;
    private double _cellHeight;

    /// <param name="clipboard">What paste reads from.</param>
    public TerminalCanvas(ITextClipboard clipboard)
    {
        _clipboard = clipboard;
        Focusable = true;
        ClipToBounds = true;
    }

    /// <summary>Raised when a keystroke or paste was not accepted by the session (for example, it has ended). Carries the reason.</summary>
    public event Action<string>? Rejected;

    /// <summary>The session shown. Setting it fits the grid to the canvas and shows the session's current screen.</summary>
    public TerminalSession? Session
    {
        get => _session;
        set
        {
            if (ReferenceEquals(_session, value))
            {
                return;
            }

            if (_session is not null)
            {
                _session.Changed -= OnSessionChanged;
            }

            _session = value;
            _scrollOffset = 0;
            _scrolledRows = value?.Screen.Capture(0).ScrolledRows ?? 0;
            if (_session is not null)
            {
                _session.Changed += OnSessionChanged;
                Fit(Bounds.Size);
            }

            InvalidateVisual();
        }
    }

    /// <summary>How many rows the view is scrolled back into history; 0 shows the live screen. Clamped to the history.</summary>
    internal int ScrollOffset => _session is null ? 0 : Snapshot().ScrollOffset;

    /// <summary>The snapshot drawn now. Output that scrolls new lines into history moves a scrolled-back view by the same count, so the lines in view stay put.</summary>
    private TerminalScreenSnapshot Snapshot()
    {
        var screen = _session!.Screen;
        var snapshot = screen.Capture(_scrollOffset);
        if (snapshot.ScrolledRows != _scrolledRows)
        {
            if (_scrollOffset > 0)
            {
                _scrollOffset += (int)(snapshot.ScrolledRows - _scrolledRows);
            }

            _scrolledRows = snapshot.ScrolledRows;
            snapshot = screen.Capture(_scrollOffset);
        }

        _scrollOffset = snapshot.ScrollOffset;
        return snapshot;
    }

    /// <summary>Command+V (Meta) or Ctrl+Shift+V.</summary>
    private static bool IsPasteGesture(KeyModifiers modifiers) =>
        modifiers == KeyModifiers.Meta || modifiers == (KeyModifiers.Control | KeyModifiers.Shift);

    /// <summary>
    /// The text as the terminal receives a paste: newlines become carriage returns. Any end-of-paste marker in the text
    /// is removed, repeatedly (removing one can join two into another); inside bracketed paste the text is framed so it
    /// cannot end the bracket early.
    /// </summary>
    private static string PasteBytes(string text, bool bracketed)
    {
        var body = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\n', '\r');
        while (body.Contains(PasteEnd, StringComparison.Ordinal))
        {
            body = body.Replace(PasteEnd, string.Empty, StringComparison.Ordinal);
        }

        return bracketed ? PasteStart + body + PasteEnd : body;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.DrawRectangle(new SolidColorBrush(TerminalPalette.Background), null, new Rect(Bounds.Size));
        EnsureMetrics();
        if (_session is null)
        {
            return;
        }

        var snapshot = Snapshot();
        var cells = snapshot.Cells.Span;
        var columns = snapshot.Size.Columns;
        for (var row = 0; row < snapshot.Size.Rows; row++)
        {
            PaintBackgrounds(context, cells.Slice(row * columns, columns), row);
            PaintText(context, cells.Slice(row * columns, columns), row);
        }

        if (snapshot.CursorVisible)
        {
            context.DrawRectangle(
                new SolidColorBrush(TerminalPalette.Foreground, 0.5),
                null,
                new Rect(snapshot.CursorColumn * _cellWidth, snapshot.CursorRow * _cellHeight, _cellWidth, _cellHeight));
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        Fit(finalSize);
        return arranged;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_session is null)
        {
            return;
        }

        // Shift+PageUp/PageDown scroll the view and are not sent. Ctrl+C is the interrupt; paste is Command+V or Ctrl+Shift+V.
        // Other keys the terminal does not map pass on to the window (shortcuts, focus).
        if (e.KeyModifiers == KeyModifiers.Shift && (e.Key == Key.PageUp || e.Key == Key.PageDown))
        {
            e.Handled = true;
            var page = Math.Max(1, _session.Size.Rows - 1);
            ScrollBy(e.Key == Key.PageUp ? page : -page);
        }
        else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            Report(_session.Interrupt());
        }
        else if (e.Key == Key.V && IsPasteGesture(e.KeyModifiers))
        {
            e.Handled = true;
            _ = PasteAsync(_session);
        }
        else if (TerminalKeys.Encode(e.Key, e.KeyModifiers, _session.Screen.ApplicationCursorKeys) is { } bytes)
        {
            e.Handled = true;
            Report(_session.Write(bytes));
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_session is null || string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl))
        {
            return;
        }

        e.Handled = true;
        Report(_session.Write(e.Text));
    }

    /// <summary>After a send: the view follows the output again; a refused send is reported.</summary>
    private void Report(OperationResult<Unit> result)
    {
        if (result.IsSuccess)
        {
            _scrollOffset = 0;
        }
        else
        {
            Rejected?.Invoke(result.Error!.Message);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_session is null)
        {
            return;
        }

        e.Handled = true;
        ScrollBy((int)Math.Round(e.Delta.Y * 3));
    }

    /// <summary>Moves the view into history (positive rows) or back toward the live screen (negative); the position is clamped to the history when drawn.</summary>
    private void ScrollBy(int rows)
    {
        // Sync the history count first, so output that arrives after this scroll is measured from here.
        Snapshot();
        _scrollOffset = Math.Max(0, _scrollOffset + rows);
        InvalidateVisual();
    }

    /// <summary>Pastes the clipboard text into <paramref name="session"/>, the session that had focus when paste was pressed.</summary>
    private async Task PasteAsync(TerminalSession session)
    {
        var text = await _clipboard.GetTextAsync();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        Report(session.Write(PasteBytes(text, session.Screen.BracketedPasteMode)));
    }

    /// <summary>Output arrives on any thread; the repaint is posted once until it runs.</summary>
    private void OnSessionChanged(TerminalSession _)
    {
        if (Interlocked.Exchange(ref _redrawQueued, 1) == 0)
        {
            _dispatcher.Post(() =>
            {
                Interlocked.Exchange(ref _redrawQueued, 0);
                InvalidateVisual();
            });
        }
    }

    private void EnsureMetrics()
    {
        if (_cellWidth > 0)
        {
            return;
        }

        var probe = new FormattedText("M", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typefaces[0], FontSize, Brushes.Black);
        _cellWidth = Math.Ceiling(probe.Width);
        _cellHeight = Math.Ceiling(probe.Height);
    }

    /// <summary>Resizes the session to the whole cells that fit in <paramref name="size"/>; nothing when no cell fits yet.</summary>
    private void Fit(Size size)
    {
        var session = _session;
        EnsureMetrics();
        if (session is null || size.Width < _cellWidth || size.Height < _cellHeight)
        {
            return;
        }

        var target = new TerminalSize(
            Math.Min((int)(size.Width / _cellWidth), TerminalSize.MaxDimension),
            Math.Min((int)(size.Height / _cellHeight), TerminalSize.MaxDimension));
        if (target != session.Size)
        {
            // A session that has ended has no terminal left to resize; the rejection is reported when a key is sent.
            _ = session.Resize(target);
        }
    }

    private void PaintBackgrounds(DrawingContext context, ReadOnlySpan<TerminalCell> cells, int row)
    {
        var top = row * _cellHeight;
        var start = 0;
        var runColor = TerminalPalette.Background;
        for (var column = 0; column <= cells.Length; column++)
        {
            var color = column < cells.Length ? CellColors(cells[column]).Background : TerminalPalette.Background;
            if (color == runColor)
            {
                continue;
            }

            if (runColor != TerminalPalette.Background)
            {
                context.DrawRectangle(
                    new SolidColorBrush(runColor),
                    null,
                    new Rect(start * _cellWidth, top, (column - start) * _cellWidth, _cellHeight));
            }

            start = column;
            runColor = color;
        }
    }

    private void PaintText(DrawingContext context, ReadOnlySpan<TerminalCell> cells, int row)
    {
        var top = row * _cellHeight;
        var runStart = 0;
        var runKey = default(TextKey);
        _run.Clear();
        for (var column = 0; column < cells.Length; column++)
        {
            var cell = cells[column];
            if (cell.Width == 0)
            {
                // The right half of a wide character; that character was drawn on its own.
                continue;
            }

            var visible = (cell.Style & TerminalCellStyle.Invisible) == 0;
            var key = new TextKey(CellColors(cell).Foreground, cell.Style & (TerminalCellStyle)TextStyles);
            if (!visible || cell.Width > 1 || (_run.Length > 0 && key != runKey))
            {
                DrawRun(context, top, runStart, runKey);
            }

            if (!visible)
            {
                continue;
            }

            if (_run.Length == 0)
            {
                runStart = column;
                runKey = key;
            }

            _run.Append(cell.Text.Length == 0 ? " " : cell.Text);
            if (cell.Width > 1)
            {
                DrawRun(context, top, runStart, runKey);
            }
        }

        DrawRun(context, top, runStart, runKey);
    }

    private void DrawRun(DrawingContext context, double top, int column, TextKey key)
    {
        if (_run.Length == 0)
        {
            return;
        }

        var bold = (key.Style & TerminalCellStyle.Bold) != 0;
        var italic = (key.Style & TerminalCellStyle.Italic) != 0;
        var dim = (key.Style & TerminalCellStyle.Dim) != 0;
        var text = new FormattedText(
            _run.ToString(),
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            _typefaces[(bold ? 1 : 0) | (italic ? 2 : 0)],
            FontSize,
            new SolidColorBrush(key.Foreground, dim ? 0.6 : 1));
        var decorations = new TextDecorationCollection();
        if ((key.Style & TerminalCellStyle.Underline) != 0)
        {
            decorations.AddRange(TextDecorations.Underline);
        }

        if ((key.Style & TerminalCellStyle.Strikethrough) != 0)
        {
            decorations.AddRange(TextDecorations.Strikethrough);
        }

        text.SetTextDecorations(decorations);
        context.DrawText(text, new Point(column * _cellWidth, top));
        _run.Clear();
    }

    /// <summary>The colors a cell is drawn with, after the theme defaults and reverse video are applied.</summary>
    private static (Color Foreground, Color Background) CellColors(in TerminalCell cell)
    {
        var foreground = TerminalPalette.Resolve(cell.Foreground, TerminalPalette.Foreground);
        var background = TerminalPalette.Resolve(cell.Background, TerminalPalette.Background);
        return (cell.Style & TerminalCellStyle.Inverse) == 0 ? (foreground, background) : (background, foreground);
    }

    private readonly record struct TextKey(Color Foreground, TerminalCellStyle Style);
}
