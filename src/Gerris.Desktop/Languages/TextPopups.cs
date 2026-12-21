using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using Gerris.Desktop.Editing;
using Gerris.Languages.Lsp;

namespace Gerris.Desktop.Languages;

/// <summary>Places popups just below a document offset of the editor.</summary>
internal static class EditorPlacement
{
    /// <summary>The point under the line of <paramref name="offset"/>, in the editor's coordinates.</summary>
    public static Point At(CodeEditor editor, int offset)
    {
        var view = editor.TextArea.TextView;
        var location = editor.TextArea.Document.GetLocation(offset);
        var point = view.GetVisualPosition(new TextViewPosition(location), VisualYPosition.LineBottom);
        return view.TranslatePoint(point, editor) ?? default;
    }
}

/// <summary>
/// Plain-text hover at the offset it was requested for. It closes when the caret moves away. The text is shown as
/// given: no links, no markup.
/// </summary>
internal sealed class HoverPopup : Popup
{
    private readonly CodeEditor _editor;
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 480, Margin = new Thickness(8, 4) };

    /// <summary>The text shown by the last <see cref="Show"/>.</summary>
    public string Text { get; private set; } = "";

    /// <param name="editor">The editor the popup is placed in.</param>
    public HoverPopup(CodeEditor editor)
    {
        _editor = editor;
        Child = new Border { Background = Brushes.Transparent, Child = _text };
        PlacementTarget = editor;
        ShouldUseOverlayLayer = true;
        IsLightDismissEnabled = false;
        editor.TextArea.Caret.PositionChanged += (_, _) => Close();
    }

    /// <summary>Shows <paramref name="info"/>'s text under <paramref name="offset"/>, the offset it was requested at.</summary>
    public void Show(HoverInfo info, int offset)
    {
        ArgumentNullException.ThrowIfNull(info);
        Text = info.Text;
        _text.Text = Text;
        var point = EditorPlacement.At(_editor, offset);
        HorizontalOffset = point.X;
        VerticalOffset = point.Y;
        if (!IsOpen)
        {
            Open();
        }
    }
}

/// <summary>
/// Signature help above the caret: the label, with the active parameter in bold. The label and parameter are plain text
/// spans, so server text is never interpreted.
/// </summary>
internal sealed class SignaturePopup : Popup
{
    private readonly CodeEditor _editor;
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 480, Margin = new Thickness(8, 4) };

    /// <summary>The label shown by the last <see cref="Show"/>.</summary>
    public string Label { get; private set; } = "";

    /// <summary>The emphasised (active parameter) part of <see cref="Label"/>; empty when the span is empty or out of range.</summary>
    public string ActiveText { get; private set; } = "";

    /// <param name="editor">The editor the popup is placed in.</param>
    public SignaturePopup(CodeEditor editor)
    {
        _editor = editor;
        Child = new Border { Background = Brushes.Transparent, Child = _text };
        PlacementTarget = editor;
        ShouldUseOverlayLayer = true;
        IsLightDismissEnabled = false;
        editor.TextArea.Caret.PositionChanged += (_, _) => Close();
    }

    /// <summary>Shows <paramref name="info"/>'s label at the caret, with its active parameter emphasised. An out-of-range span is shown without emphasis.</summary>
    public void Show(SignatureInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var label = info.Label;
        var start = Math.Clamp(info.ActiveParameter.Start, 0, label.Length);
        var end = Math.Clamp(info.ActiveParameter.End, start, label.Length);
        Label = label;
        ActiveText = label[start..end];
        _text.Inlines = new InlineCollection
        {
            new Run(label[..start]),
            new Run(ActiveText) { FontWeight = FontWeight.Bold },
            new Run(label[end..]),
        };
        var point = EditorPlacement.At(_editor, _editor.Session!.Selection.Caret);
        HorizontalOffset = point.X;
        VerticalOffset = point.Y;
        if (!IsOpen)
        {
            Open();
        }
    }
}
