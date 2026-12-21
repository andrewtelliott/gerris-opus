using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Folding;

namespace Gerris.Desktop.Editing;

/// <summary>
/// Fold ranges by indentation, for any language: a line followed by more deeply indented lines heads a region that
/// runs from the end of that line to the end of the last such line. Blank lines never head or end a region, so a
/// closing brace on its own line stays visible below the fold.
/// </summary>
internal static class FoldRanges
{
    /// <summary>The regions of <paramref name="document"/>, sorted by start offset as <see cref="FoldingManager.UpdateFoldings"/> requires.</summary>
    /// <param name="tabSize">Columns per tab stop when comparing tabs with spaces.</param>
    public static List<NewFolding> ByIndentation(TextDocument document, int tabSize)
    {
        var folds = new List<NewFolding>();
        var open = new Stack<(int Indent, int EndOffset)>();
        var lastTextEnd = 0;
        for (var line = document.GetLineByNumber(1); line is not null; line = line.NextLine)
        {
            var indent = Indent(document, line, tabSize);
            if (indent < 0)
            {
                continue;
            }

            while (open.Count > 0 && open.Peek().Indent >= indent)
            {
                Close(folds, open.Pop().EndOffset, lastTextEnd);
            }

            open.Push((indent, line.EndOffset));
            lastTextEnd = line.EndOffset;
        }

        while (open.Count > 0)
        {
            Close(folds, open.Pop().EndOffset, lastTextEnd);
        }

        folds.Sort(static (a, b) => a.StartOffset.CompareTo(b.StartOffset));
        return folds;
    }

    /// <summary>A header whose last deeper line is itself has nothing to fold.</summary>
    private static void Close(List<NewFolding> folds, int headerEnd, int lastTextEnd)
    {
        if (lastTextEnd > headerEnd)
        {
            folds.Add(new NewFolding(headerEnd, lastTextEnd));
        }
    }

    /// <summary>The column of the line's first non-blank character; -1 for an empty or all-blank line.</summary>
    private static int Indent(TextDocument document, DocumentLine line, int tabSize)
    {
        var column = 0;
        var end = line.EndOffset;
        for (var offset = line.Offset; offset < end; offset++)
        {
            switch (document.GetCharAt(offset))
            {
                case ' ':
                    column++;
                    break;
                case '\t':
                    column += tabSize - (column % tabSize);
                    break;
                default:
                    return column;
            }
        }

        return -1;
    }
}

/// <summary>
/// Code folding for one text area with AvaloniaEdit's own <see cref="FoldingManager"/>, fold margin and fold
/// rendering; Gerris only supplies the ranges (<see cref="FoldRanges"/>). Folding hides lines in the view and never
/// touches the text. The ranges are recomputed a moment after the last change, not per keystroke, and not at all
/// above <see cref="MaxLines"/>. The caret never rests inside a folded region: folding one around it moves it to
/// the region's first line, and AvaloniaEdit unfolds a region the caret moves into.
/// </summary>
internal sealed class EditorFolding
{
    /// <summary>Documents with more lines are shown without fold regions: the scan runs on the UI thread.</summary>
    public const int MaxLines = 100_000;

    private readonly TextArea _area;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(300) };

    /// <summary>Installed for the text area's current document; AvaloniaEdit binds a folding manager to one document.</summary>
    private FoldingManager? _manager;

    /// <summary>False for large files: no regions are computed and none are shown. Set when the document opens.</summary>
    public bool Enabled { get; set; } = true;

    public EditorFolding(TextArea area)
    {
        _area = area;
        _refresh.Tick += (_, _) => Update();
        area.DocumentChanged += (_, e) => Attach(e.OldDocument, e.NewDocument);

        // The fold margin toggles a region on pointer press and marks the press handled.
        area.AddHandler(InputElement.PointerPressedEvent, (_, _) => MoveCaretOutOfFolds(), RoutingStrategies.Bubble, handledEventsToo: true);
        Attach(null, area.Document);
    }

    /// <summary>The current regions, sorted by start offset.</summary>
    public IEnumerable<FoldingSection> Sections => _manager?.AllFoldings ?? [];

    /// <summary>Recomputes the regions now. Regions that still start at the same place stay folded or unfolded as they were.</summary>
    public void Update()
    {
        _refresh.Stop();
        if (!Enabled || _manager is not { } manager)
        {
            return;
        }

        if (_area.Document.LineCount <= MaxLines)
        {
            manager.UpdateFoldings(FoldRanges.ByIndentation(_area.Document, _area.Options.IndentationSize), -1);
        }
        else if (manager.AllFoldings.Any())
        {
            manager.Clear();
        }
    }

    /// <summary>Folds or unfolds the region headed by <paramref name="line"/> (0-based). False when no region starts on that line.</summary>
    public bool SetFolded(int line, bool folded)
    {
        if (_manager is not { } manager || line < 0 || line >= _area.Document.LineCount)
        {
            return false;
        }

        var header = _area.Document.GetLineByNumber(line + 1);
        var section = manager.GetNextFolding(header.Offset);
        if (section is null || section.StartOffset > header.EndOffset)
        {
            return false;
        }

        section.IsFolded = folded;
        MoveCaretOutOfFolds();
        return true;
    }

    private void Attach(TextDocument? oldDocument, TextDocument? newDocument)
    {
        _refresh.Stop();
        if (oldDocument is not null)
        {
            oldDocument.Changed -= OnTextChanged;
        }

        if (_manager is { } manager)
        {
            FoldingManager.Uninstall(manager);
            _manager = null;
        }

        if (newDocument is not null)
        {
            _manager = FoldingManager.Install(_area);
            newDocument.Changed += OnTextChanged;
            _refresh.Start();
        }
    }

    private void OnTextChanged(object? sender, DocumentChangeEventArgs e)
    {
        _refresh.Stop();
        _refresh.Start();
    }

    /// <summary>A caret hidden inside a folded region goes to the start of the outermost such region (the end of its first line).</summary>
    private void MoveCaretOutOfFolds()
    {
        if (_manager is not { } manager)
        {
            return;
        }

        var caret = _area.Caret.Offset;
        var visible = caret;
        foreach (var section in manager.GetFoldingsContaining(caret))
        {
            if (section.IsFolded && section.StartOffset < visible && caret < section.EndOffset)
            {
                visible = section.StartOffset;
            }
        }

        if (visible != caret)
        {
            _area.ClearSelection();
            _area.Caret.Offset = visible;
        }
    }
}
