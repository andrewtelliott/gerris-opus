using System.Text;
using Gerris.Platform.Terminals;
using Emulator = XTerm.Terminal;
using EmulatorAttributes = XTerm.Buffer.AttributeData;
using EmulatorColorMode = XTerm.Common.ColorMode;
using EmulatorOptions = XTerm.Options.TerminalOptions;

namespace Gerris.Tools.Terminals;

public enum TerminalColorKind
{
    /// <summary>The theme's default foreground or background.</summary>
    Default,

    /// <summary>An index into the 256-color palette (0-15 are the ANSI colors).</summary>
    Palette,

    /// <summary>A direct color, <c>0xRRGGBB</c>.</summary>
    Rgb,
}

public readonly record struct TerminalColor(TerminalColorKind Kind, int Value);

[Flags]
public enum TerminalCellStyle
{
    None = 0,
    Bold = 1,
    Dim = 2,
    Italic = 4,
    Underline = 8,
    Inverse = 16,
    Invisible = 32,
    Strikethrough = 64,
}

/// <summary>
/// One character cell. <see cref="Width"/> is 2 for a wide character and 0 for the cell it covers to its right
/// (whose <see cref="Text"/> is empty).
/// </summary>
public readonly record struct TerminalCell(string Text, int Width, TerminalColor Foreground, TerminalColor Background, TerminalCellStyle Style);

/// <summary>
/// An immutable copy of the terminal grid: <c>Size.Rows</c> rows of <c>Size.Columns</c> cells, row-major. Row 0 is
/// the top of the screen, or <see cref="ScrollOffset"/> rows into the history above it. <see cref="ScrolledRows"/>
/// counts every row that has left the top of the screen since the screen was created; unlike <see cref="HistoryRows"/>
/// it keeps growing once the history is full.
/// </summary>
public sealed record TerminalScreenSnapshot(
    TerminalSize Size,
    ReadOnlyMemory<TerminalCell> Cells,
    int CursorColumn,
    int CursorRow,
    bool CursorVisible,
    int HistoryRows,
    int ScrollOffset,
    long Version,
    long ScrolledRows)
{
    public TerminalCell this[int row, int column] => Cells.Span[(row * Size.Columns) + column];

    /// <summary>The row's text without trailing blanks.</summary>
    public string RowText(int row)
    {
        var text = new StringBuilder(Size.Columns);
        foreach (var cell in Cells.Span.Slice(row * Size.Columns, Size.Columns))
        {
            text.Append(cell.Text);
        }

        return text.ToString().TrimEnd();
    }
}

/// <summary>
/// The rendered state of a terminal: what its output has drawn so far (text, colors, cursor, bounded history).
/// VT/xterm interpretation is delegated to the XTerm.NET library; this type only serializes access to it and
/// copies its grid out as snapshots that a UI or an agent can read from any thread.
/// </summary>
public sealed class TerminalScreen
{
    /// <summary>The <c>TERM</c> value whose capabilities the emulator implements.</summary>
    public const string TerminalType = "xterm-256color";

    private readonly Lock _gate = new();
    private readonly Emulator _emulator;
    private string _title = string.Empty;
    private long _version;

    /// <param name="size">Initial grid size.</param>
    /// <param name="historyRows">Rows kept above the screen once they scroll off; older rows are dropped.</param>
    public TerminalScreen(TerminalSize size, int historyRows)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(historyRows);
        if (!size.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Invalid terminal size.");
        }

        // The emulator owns nothing unmanaged, so the screen needs no disposal. Clipboard, window and
        // notification requests from the hosted program are deliberately left unhandled.
        _emulator = new Emulator(new EmulatorOptions { Cols = size.Columns, Rows = size.Rows, Scrollback = historyRows, TermName = TerminalType });
        _emulator.DataReceived += (_, reply) => Reply?.Invoke(reply.Data);
        _emulator.TitleChanged += (_, change) => _title = change.Title;
    }

    /// <summary>Increases with every write and resize; a renderer re-captures only when it changed.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>The window title the hosted program last set (OSC 0/2), or empty.</summary>
    public string Title
    {
        get
        {
            lock (_gate)
            {
                return _title;
            }
        }
    }

    /// <summary>Whether the hosted program asked for application cursor keys (DECCKM): arrow keys then send SS3 sequences.</summary>
    public bool ApplicationCursorKeys
    {
        get
        {
            lock (_gate)
            {
                return _emulator.ApplicationCursorKeys;
            }
        }
    }

    /// <summary>Whether the hosted program asked for bracketed paste (DECSET 2004): pasted text is then wrapped in its markers.</summary>
    public bool BracketedPasteMode
    {
        get
        {
            lock (_gate)
            {
                return _emulator.BracketedPasteMode;
            }
        }
    }

    /// <summary>
    /// Receives what the emulator answers to queries in the output (cursor position, device attributes); the
    /// owner forwards it to the program as input. Called while output is being interpreted: must not block.
    /// </summary>
    internal Action<string>? Reply { get; set; }

    /// <summary>Interprets terminal output. UTF-8 sequences may be split across calls.</summary>
    public void Write(ReadOnlySpan<byte> output)
    {
        lock (_gate)
        {
            _emulator.Write(output);
            _version++;
        }
    }

    public void Resize(TerminalSize size)
    {
        if (!size.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Invalid terminal size.");
        }

        lock (_gate)
        {
            _emulator.Resize(size.Columns, size.Rows);
            _version++;
        }
    }

    /// <summary>Copies the grid. <paramref name="scrollOffset"/> rows of history are shown above the screen (clamped to what exists).</summary>
    public TerminalScreenSnapshot Capture(int scrollOffset = 0)
    {
        lock (_gate)
        {
            var buffer = _emulator.Buffer;
            var size = new TerminalSize(_emulator.Cols, _emulator.Rows);
            var history = buffer.YBase;
            var scrolledRows = history + buffer.TrimmedLines;
            var offset = Math.Clamp(scrollOffset, 0, history);
            var cells = new TerminalCell[size.Rows * size.Columns];
            for (var row = 0; row < size.Rows; row++)
            {
                var line = buffer.GetLine(history - offset + row);
                for (var column = 0; column < size.Columns; column++)
                {
                    cells[(row * size.Columns) + column] = line is null ? Blank : Convert(line[column]);
                }
            }

            return new TerminalScreenSnapshot(
                size, cells, buffer.X, buffer.Y + offset, _emulator.CursorVisible && buffer.Y + offset < size.Rows, history, offset, _version, scrolledRows);
        }
    }

    /// <summary>The screen's rows as plain text, trailing blanks removed.</summary>
    public IReadOnlyList<string> Lines()
    {
        lock (_gate)
        {
            var buffer = _emulator.Buffer;
            var lines = new string[_emulator.Rows];
            for (var row = 0; row < lines.Length; row++)
            {
                lines[row] = buffer.GetLine(buffer.YBase + row)?.TranslateToString(trimRight: true) ?? string.Empty;
            }

            return lines;
        }
    }

    private static TerminalCell Blank => new(" ", 1, default, default, TerminalCellStyle.None);

    private static TerminalCell Convert(XTerm.Buffer.BufferCell cell)
    {
        var attributes = cell.Attributes;
        return new TerminalCell(
            cell.Content,
            cell.Width,
            Color(attributes.GetFgColor(), attributes.GetFgColorKind()),
            Color(attributes.GetBgColor(), attributes.GetBgColorKind()),
            Style(attributes));
    }

    private static TerminalColor Color(int value, EmulatorColorMode kind) => kind switch
    {
        EmulatorColorMode.RGB => new TerminalColor(TerminalColorKind.Rgb, value & 0xFFFFFF),
        EmulatorColorMode.Default => default,
        _ => new TerminalColor(TerminalColorKind.Palette, value),
    };

    private static TerminalCellStyle Style(EmulatorAttributes attributes) =>
        (attributes.IsBold() ? TerminalCellStyle.Bold : TerminalCellStyle.None)
        | (attributes.IsDim() ? TerminalCellStyle.Dim : TerminalCellStyle.None)
        | (attributes.IsItalic() ? TerminalCellStyle.Italic : TerminalCellStyle.None)
        | (attributes.IsUnderline() ? TerminalCellStyle.Underline : TerminalCellStyle.None)
        | (attributes.IsInverse() ? TerminalCellStyle.Inverse : TerminalCellStyle.None)
        | (attributes.IsInvisible() ? TerminalCellStyle.Invisible : TerminalCellStyle.None)
        | (attributes.IsStrikethrough() ? TerminalCellStyle.Strikethrough : TerminalCellStyle.None);
}
