using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using Document = Gerris.Core.Documents.Document;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The code editor control: AvaloniaEdit renders and takes pointer input, but its document is only the
/// <see cref="DocumentMirror"/> of a core document. AvaloniaEdit's own editing, caret-navigation and undo handlers
/// are removed and its text area refuses direct edits, so text can only change through the
/// <see cref="EditorSession"/> (and therefore through the core).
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

    private readonly TextEditor _editor = new()
    {
        ShowLineNumbers = true,
        FontFamily = new FontFamily("Menlo, Cascadia Mono, Consolas, monospace"),
        FontSize = 13,
    };

    public CodeEditor()
    {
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

        area.TextEntering += OnTextEntering;
        Child = _editor;
    }

    /// <summary>The open document's session; null while no document is shown.</summary>
    public EditorSession? Session { get; private set; }

    /// <summary>The AvaloniaEdit text area that renders the mirror (focus target; margins and layers attach here).</summary>
    public TextArea TextArea => _editor.TextArea;

    /// <summary>Shows <paramref name="document"/>, replacing whatever was shown before.</summary>
    public void Open(Document document)
    {
        CloseDocument();
        Session = new EditorSession(document);
        Session.SelectionChanged += ShowSelection;
        _editor.Document = Session.Mirror.Text;
        ShowSelection();
    }

    public void CloseDocument()
    {
        if (Session is not { } session)
        {
            return;
        }

        Session = null;
        session.SelectionChanged -= ShowSelection;
        session.Dispose();
        _editor.Document = new TextDocument();
    }

    /// <summary>
    /// Typed and composed text arrives here before AvaloniaEdit would insert it. Marking it handled keeps
    /// AvaloniaEdit away from its document: the text goes to the core and comes back as a replay.
    /// </summary>
    private void OnTextEntering(object? sender, TextInputEventArgs e)
    {
        e.Handled = true;
        if (Session is { } session && e.Text is { Length: > 0 } text && session.InsertText(text))
        {
            TextArea.Caret.BringCaretToView();
        }
    }

    private void ShowSelection()
    {
        if (Session is not { } session)
        {
            return;
        }

        TextArea.Selection = Selection.Create(TextArea, session.Selection.Anchor, session.Selection.Caret);
        TextArea.Caret.Offset = session.Selection.Caret;
    }

    /// <summary>Tells AvaloniaEdit that none of its text may be edited directly (unlike read-only mode, input methods stay enabled).</summary>
    private sealed class CoreOwnedText : IReadOnlySectionProvider
    {
        public static CoreOwnedText Instance { get; } = new();

        public bool CanInsert(int offset) => false;

        public IEnumerable<ISegment> GetDeletableSegments(ISegment segment) => [];
    }
}
