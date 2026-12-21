using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using Gerris.Core.Documents;
using Gerris.Core.Settings;
using Gerris.Core.Text;
using System.Diagnostics;
using Gerris.Desktop.Appearance;
using Document = Gerris.Core.Documents.Document;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The code editor control: AvaloniaEdit renders and takes pointer input, but its document is only the
/// <see cref="DocumentMirror"/> of a core document. AvaloniaEdit's own editing, caret-navigation and undo handlers
/// are removed and its text area refuses direct edits, so text can only change through the
/// <see cref="EditorSession"/> (and therefore through the core). The session's selection is the one selection:
/// keys move it here, pointer selections made by AvaloniaEdit are adopted into it, and it is shown back in the view.
/// </summary>
internal sealed class CodeEditor : Decorator
{
    private static readonly Cursor TextCursor = new(StandardCursorType.Ibeam);

    /// <summary>
    /// AvaloniaEdit 12.0.0's own text-area template, minus its watermark. The stock template shows the watermark
    /// through a binding on <c>Document.Text</c>, which builds the whole document as one string after every change:
    /// a full copy per keystroke. Gerris shows no watermark, so the template is the same margins and text view only.
    /// </summary>
    private static readonly FuncControlTemplate<TextArea> TextAreaTemplate = new((area, scope) =>
    {
        var margins = new ItemsControl
        {
            Focusable = false,
            ItemsSource = area.LeftMargins,
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal }),
        };
        DockPanel.SetDock(margins, Dock.Left);
        var textView = new ContentPresenter
        {
            Name = "PART_CP",
            Focusable = false,
            Cursor = TextCursor,
            [!ContentPresenter.BackgroundProperty] = area[!TemplatedControl.BackgroundProperty],
        };
        return new DockPanel
        {
            Focusable = false,
            [!Panel.BackgroundProperty] = area[!TemplatedControl.BackgroundProperty],
            Children = { margins, textView.RegisterInNameScope(scope) },
        };
    });

    private static readonly LineSpans NoSpans = static _ => [];

    private readonly TextEditor _editor = new()
    {
        ShowLineNumbers = true,
        FontFamily = new FontFamily(EditorAppearance.BuiltInFontFamily),
        FontSize = EditorSettings.DefaultFontSize,
    };

    private readonly ITextClipboard _clipboard;
    private readonly EditorHighlighting? _highlighting;

    /// <summary>True while the selection is being copied between the session and the view, in either direction.</summary>
    private bool _syncingSelection;

    /// <summary>The highlights of the shown document; null while no document is shown or no highlighting services were given.</summary>
    private DocumentHighlighter? _highlighter;

    /// <summary>The version and visible range of the last highlight request, so a repeated layout pass asks nothing again.</summary>
    private (long Version, TextRange Visible)? _lastRequest;

    /// <param name="clipboard">The clipboard for cut, copy and paste; the platform clipboard of the editor's window when null.</param>
    /// <param name="highlighting">The parser and highlighters shown documents are colored with; without them the text is plain.</param>
    public CodeEditor(ITextClipboard? clipboard = null, EditorHighlighting? highlighting = null)
    {
        _clipboard = clipboard ?? new PlatformTextClipboard(this);
        _highlighting = highlighting;
        var area = _editor.TextArea;
        area.Template = TextAreaTemplate;
        area.ReadOnlySectionProvider = CoreOwnedText.Instance;
        _editor.Options.EnableRectangularSelection = false;
        _editor.Options.EnableTextDragDrop = false;
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;

        var input = area.DefaultInputHandler;
        input.NestedInputHandlers.Remove(input.CaretNavigation);
        input.NestedInputHandlers.Remove(input.Editing);
        foreach (var binding in input.CommandBindings.ToArray())
        {
            input.CommandBindings.Remove(binding);
        }

        // Gutter, left to right: markers, AvaloniaEdit's line numbers and separator, AvaloniaEdit's fold margin.
        area.LeftMargins.Insert(0, Markers);
        Folding = new EditorFolding(area);
        Colorizer = new SyntaxColorizer(SyntaxPalette.Create(isDark: false), NoSpans);
        area.TextView.LineTransformers.Add(Colorizer);
        _editor.TextChanged += (_, _) => Colorizer.Invalidate();
        area.TextView.VisualLinesChanged += (_, _) => Highlight(null);

        area.TextEntering += OnTextEntering;
        area.Caret.PositionChanged += (_, _) => AdoptViewSelection();
        area.SelectionChanged += (_, _) => AdoptViewSelection();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Child = _editor;
        GoToLinePrompt = new GoToLinePrompt(this);
        LogicalChildren.Add(GoToLinePrompt);
    }

    /// <summary>The open document's session; null while no document is shown.</summary>
    public EditorSession? Session { get; private set; }

    /// <summary>The go-to-line prompt that Ctrl+G opens over the text (Control on every platform; Cmd+G is find-next on macOS).</summary>
    public GoToLinePrompt GoToLinePrompt { get; }

    /// <summary>Breakpoint and diagnostic markers of the shown document.</summary>
    public MarkerMargin Markers { get; } = new();

    /// <summary>Fold regions of the shown document.</summary>
    public EditorFolding Folding { get; }

    /// <summary>Paints the highlight spans of the shown document; its span source is set by the highlighting.</summary>
    internal SyntaxColorizer Colorizer { get; }

    /// <summary>The AvaloniaEdit text area that renders the mirror (focus target; margins and layers attach here).</summary>
    public TextArea TextArea => _editor.TextArea;

    /// <summary>Shows <paramref name="document"/>, replacing whatever was shown before.</summary>
    public void Open(Document document, LoadMode mode)
    {
        CloseDocument();
        Session = new EditorSession(document, _clipboard);
        Session.SelectionChanged += ShowSelection;
        _editor.Document = Session.Mirror.Text;
        Folding.Enabled = mode.AllowsExpensiveFeatures();
        if (mode.AllowsExpensiveFeatures())
        {
            OpenHighlighting(Session);
        }
        ShowSelection();
    }

    /// <summary>Shows the font, size, colors and palette of <paramref name="appearance"/>. The text is not reparsed.</summary>
    public void Apply(EditorAppearance appearance)
    {
        _editor.FontFamily = new FontFamily(appearance.FontFamily);
        _editor.FontSize = appearance.FontSize;
        _editor.Background = new ImmutableSolidColorBrush(appearance.Background);
        _editor.Foreground = appearance.Foreground;
        Colorizer.SetPalette(appearance.Palette);
        TextArea.TextView.Redraw();
    }

    public void CloseDocument()
    {
        if (Session is not { } session)
        {
            return;
        }

        Session = null;
        session.SelectionChanged -= ShowSelection;
        CloseHighlighting(session);
        session.Dispose();
        _editor.Document = new TextDocument();
    }

    /// <summary>The highlights of the shown document, for tests; null when none are shown or no services were given.</summary>
    internal DocumentHighlighter? Highlights => _highlighter;

    private void OpenHighlighting(EditorSession session)
    {
        if (_highlighting is not { } services)
        {
            return;
        }

        var highlighter = new DocumentHighlighter(ct => services.Lease(session.Document, ct), services.Parser, services.TreeSitter, services.Fallback);
        _highlighter = highlighter;
        Colorizer.SetSpans(line => highlighter.SpansOf(line.LineNumber - 1));
        highlighter.Changed += OnHighlightsChanged;
        session.Mirror.Replayed += OnReplayed;
        session.LanguageChanged += OnLanguageChanged;
        OnLanguageChanged();
    }

    private void CloseHighlighting(EditorSession session)
    {
        if (_highlighter is not { } highlighter)
        {
            return;
        }

        session.Mirror.Replayed -= OnReplayed;
        session.LanguageChanged -= OnLanguageChanged;
        highlighter.Changed -= OnHighlightsChanged;
        highlighter.Dispose();
        _highlighter = null;
        _lastRequest = null;
        Colorizer.SetSpans(NoSpans);
    }

    /// <summary>Selects the shown document's language again, for a change the selection depends on: the trust of its workspace.</summary>
    public void RefreshHighlighting() => OnLanguageChanged();

    private void OnLanguageChanged() => Background(ChangeLanguageAsync);

    private async Task ChangeLanguageAsync()
    {
        if (_highlighter is not { } highlighter || Session is not { } session)
        {
            return;
        }

        await highlighter.SetLanguageAsync(session.Language, _highlighting!.Workspace());
        _lastRequest = null;
        await HighlightAsync(null);
    }

    /// <summary>
    /// Runs highlighting work that no caller awaits. An exception is traced rather than left to escape: an async void
    /// handler would take the process down. A cancelled update (the document closed while it ran) is expected and dropped.
    /// </summary>
    private static async void Background(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Trace.TraceError($"Syntax highlighting failed: {e}");
        }
    }

    private void OnReplayed(DocumentChange change) => Highlight(change);

    private void OnHighlightsChanged()
    {
        Colorizer.Invalidate();
        TextArea.TextView.Redraw();
    }

    /// <summary>
    /// Asks the highlighter for the visible range at the mirror's version. A view change without a document change
    /// (scrolling, a repeated layout pass) asks again only when the visible range moved. Nothing is asked while a
    /// replay is writing the mirror; the replay asks after it.
    /// </summary>
    private void Highlight(DocumentChange? change) => Background(() => HighlightAsync(change));

    private async Task HighlightAsync(DocumentChange? change)
    {
        if (_highlighter is not { } highlighter || Session is not { } session || session.Mirror.IsReplaying || VisibleRange() is not { } visible)
        {
            return;
        }

        var version = session.Mirror.Version;
        if (change is null && _lastRequest == (version.Value, visible))
        {
            return;
        }

        _lastRequest = (version.Value, visible);
        await highlighter.UpdateAsync(version, session.Mirror.Snapshot, change, visible);
    }

    /// <summary>The offsets from the first visible line's start to the last visible line's end; null while the layout is invalid (a later layout pass asks again).</summary>
    private TextRange? VisibleRange()
    {
        var view = TextArea.TextView;
        if (!view.VisualLinesValid)
        {
            return null;
        }

        var lines = view.VisualLines;
        return lines.Count == 0 ? null : TextRange.FromBounds(lines[0].FirstDocumentLine.Offset, lines[^1].LastDocumentLine.EndOffset);
    }

    /// <summary>
    /// Typed and composed text arrives here before AvaloniaEdit would insert it. Marking it handled keeps
    /// AvaloniaEdit away from its document: the text goes to the core and comes back as a replay.
    /// </summary>
    private void OnTextEntering(object? sender, TextInputEventArgs e)
    {
        e.Handled = true;
        if (Session is not { } session || e.Text is not { Length: > 0 } text)
        {
            return;
        }

        // Some platforms deliver Enter as text; it becomes the document's line terminator like the key does.
        var isLineBreak = text is "\r" or "\n" or "\r\n";
        if (isLineBreak ? session.InsertNewline() : session.InsertText(text))
        {
            TextArea.Caret.BringCaretToView();
        }
    }

    /// <summary>Keys reach the editor here, before AvaloniaEdit's text area sees them.</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Session is { } session && ReferenceEquals(e.Source, TextArea) && Application.Current?.PlatformSettings is { } platform)
        {
            e.Handled = HandleKey(session, e, platform.HotkeyConfiguration);
        }
    }

    private bool HandleKey(EditorSession session, KeyEventArgs e, PlatformHotkeyConfiguration keys)
    {
        if (e.Key == Key.G && e.KeyModifiers == KeyModifiers.Control)
        {
            GoToLinePrompt.ShowPrompt();
            return true;
        }

        if (EditorKeyMap.Matches(keys.Copy, e))
        {
            Complete(session.CopyAsync());
            return true;
        }

        if (EditorKeyMap.Matches(keys.Cut, e))
        {
            Complete(session.CutAsync());
            return true;
        }

        if (EditorKeyMap.Matches(keys.Paste, e))
        {
            Complete(session.PasteAsync());
            return true;
        }

        if (EditorKeyMap.Matches(keys.Undo, e))
        {
            session.Undo();
        }
        else if (EditorKeyMap.Matches(keys.Redo, e))
        {
            session.Redo();
        }
        else if (EditorKeyMap.Matches(keys.SelectAll, e))
        {
            session.SelectAll();
        }
        else if (e.Key == Key.OemQuestion && e.KeyModifiers == keys.CommandModifiers)
        {
            // The slash key with the platform's command key (Control, Command on macOS).
            session.ToggleLineComment();
        }
        else if (EditorKeyMap.Motion(e, keys, out var extend) is { } motion)
        {
            session.Move(motion, extend, PageLines);
        }
        else if (!TryLineCommand(session, e, keys) && !TryEdit(session, e))
        {
            return false;
        }

        TextArea.Caret.BringCaretToView();
        return true;
    }

    /// <summary>Clipboard commands end when the platform clipboard answers; the caret is brought into view if the text changed.</summary>
    private async void Complete(Task<bool> command)
    {
        if (await command)
        {
            TextArea.Caret.BringCaretToView();
        }
    }

    /// <summary>Shift+Alt+Down duplicates the touched lines; Shift+K with the platform's command key (Control, Command on macOS) deletes them.</summary>
    private static bool TryLineCommand(EditorSession session, KeyEventArgs e, PlatformHotkeyConfiguration keys)
    {
        if (e.Key == Key.Down && e.KeyModifiers == (KeyModifiers.Shift | KeyModifiers.Alt))
        {
            session.DuplicateLines();
            return true;
        }

        if (e.Key == Key.K && e.KeyModifiers == (keys.CommandModifiers | KeyModifiers.Shift))
        {
            session.DeleteLines();
            return true;
        }

        return false;
    }

    /// <summary>The editing keys that are not text input. Shift does not change them, except that Tab indents and Shift+Tab outdents.</summary>
    private static bool TryEdit(EditorSession session, KeyEventArgs e)
    {
        if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift))
        {
            return false;
        }

        switch (e.Key)
        {
            case Key.Back:
                session.Backspace();
                return true;
            case Key.Delete:
                session.DeleteForward();
                return true;
            case Key.Enter:
                session.InsertNewline();
                return true;
            case Key.Tab when e.KeyModifiers == KeyModifiers.None:
                session.Indent();
                return true;
            case Key.Tab:
                session.Outdent();
                return true;
            default:
                return false;
        }
    }

    /// <summary>Whole lines that fit the viewport, less one line of overlap.</summary>
    private int PageLines
    {
        get
        {
            var view = TextArea.TextView;
            return view.DefaultLineHeight > 0 ? Math.Max(1, (int)(view.Bounds.Height / view.DefaultLineHeight) - 1) : 1;
        }
    }

    private void ShowSelection()
    {
        if (_syncingSelection || Session is not { } session)
        {
            return;
        }

        _syncingSelection = true;
        try
        {
            TextArea.Selection = Selection.Create(TextArea, session.Selection.Anchor, session.Selection.Caret);
            TextArea.Caret.Offset = session.Selection.Caret;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    /// <summary>
    /// AvaloniaEdit moved its caret or selection itself (pointer click, drag, double click): take that over as the
    /// session's selection. Its own adjustments while a change is replayed are ignored; the session maps the
    /// selection through the change and shows it afterwards.
    /// </summary>
    private void AdoptViewSelection()
    {
        if (_syncingSelection || Session is not { } session || session.Mirror.IsReplaying)
        {
            return;
        }

        var caret = TextArea.Caret.Offset;
        var view = TextArea.Selection;
        var adopted = new TextSelection(view.IsEmpty ? caret : TextArea.Document.GetOffset(view.StartPosition.Location), caret);
        if (adopted == session.Selection)
        {
            return;
        }

        _syncingSelection = true;
        try
        {
            session.Select(adopted);
        }
        finally
        {
            _syncingSelection = false;
        }

        if (session.Selection != adopted)
        {
            // The view stood on a position that is not a valid caret stop; put it where the session snapped to.
            ShowSelection();
        }
    }

    /// <summary>Tells AvaloniaEdit that none of its text may be edited directly (unlike read-only mode, input methods stay enabled).</summary>
    private sealed class CoreOwnedText : IReadOnlySectionProvider
    {
        public static CoreOwnedText Instance { get; } = new();

        public bool CanInsert(int offset) => false;

        public IEnumerable<ISegment> GetDeletableSegments(ISegment segment) => [];
    }
}
