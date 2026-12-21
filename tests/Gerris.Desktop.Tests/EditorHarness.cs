using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>A focused <see cref="CodeEditor"/> in a shown headless window, editing a core document. Create and use inside <see cref="UiSession.Run"/>.</summary>
internal sealed class EditorHarness
{
    public EditorHarness(string text, NewlineKind newline = NewlineKind.Lf, EditorHighlighting? highlighting = null)
        : this(new Document(TextBuffer.FromText(text), new DocumentFormat(TextEncodingKind.Utf8, newline)), highlighting)
    {
    }

    public EditorHarness(Document document, EditorHighlighting? highlighting = null, LoadMode mode = LoadMode.Normal)
    {
        Document = document;
        Editor = new CodeEditor(Clipboard, highlighting);
        Window = new Window { Width = 800, Height = 600, Content = Editor };
        Window.Show();
        UiSession.Pump();
        Editor.Open(document, mode);
        Editor.TextArea.Focus();
        Assert.IsTrue(Editor.TextArea.IsFocused, "the text area must hold the keyboard focus for input tests");
    }

    public Document Document { get; }

    /// <summary>The clipboard the editor cuts, copies and pastes through (never the machine's).</summary>
    public FakeClipboard Clipboard { get; } = new();

    public CodeEditor Editor { get; }

    public Window Window { get; }

    public EditorSession Session => Editor.Session!;

    /// <summary>The authoritative text.</summary>
    public string CoreText => Document.Snapshot.GetText();

    /// <summary>What the AvaloniaEdit control shows.</summary>
    public string ViewText => Editor.TextArea.Document.Text;

    /// <summary>Text input as the platform delivers it for typed characters, followed by a rendered frame.</summary>
    public void Type(string text) => Window.KeyTextInput(text);

    /// <summary>The same text-input event at the focused text area, without laying out and rendering a frame afterwards.</summary>
    public void TypeWithoutFrame(string text) =>
        Editor.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });

    public void Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Window.KeyPress(key, modifiers, PhysicalKey.None, null);
        Window.KeyRelease(key, modifiers, PhysicalKey.None, null);
    }

    /// <summary>Presses a gesture taken from the platform's hotkey configuration (key and keyboard modifiers share their bit values).</summary>
    public void Press(KeyGesture gesture) => Press(gesture.Key, (RawInputModifiers)(int)gesture.KeyModifiers);

    public void Close() => Window.Close();
}
