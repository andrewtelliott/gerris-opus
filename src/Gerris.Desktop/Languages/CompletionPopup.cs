using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit.Editing;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Languages;

/// <summary>
/// The completion popup at the caret. It never takes the keyboard: typing goes on into the editor. While it is open,
/// Up and Down move the selection, Enter and Tab accept it, Escape closes it, and a commit character of the selected
/// entry accepts it and then types the character. Typed word characters filter the list locally from the word's start
/// (<see cref="CompletionList.ReplaceStart"/>); a list marked incomplete is requested again as the filter changes. Any
/// other typed character closes it.
/// </summary>
internal sealed class CompletionPopup : Popup
{
    private readonly CodeEditor _editor;
    private readonly Func<Task> _refetch;
    private readonly ListBox _items = new() { MaxHeight = 220, MinWidth = 260, Focusable = false };
    private CompletionList? _source;
    private List<CompletionEntry> _shown = [];
    private string? _requestedPrefix;
    private bool _changing;

    /// <param name="editor">The editor the popup belongs to; its caret and text drive the filter.</param>
    /// <param name="refetch">Requests the completion list again at the caret, for incomplete lists.</param>
    public CompletionPopup(CodeEditor editor, Func<Task> refetch)
    {
        _editor = editor;
        _refetch = refetch;
        Child = new FlyoutPresenter { Content = _items };
        PlacementTarget = editor;
        Placement = PlacementMode.AnchorAndGravity;
        PlacementAnchor = PopupAnchor.TopLeft;
        PlacementGravity = PopupGravity.Bottom;
        ShouldUseOverlayLayer = true;
        IsLightDismissEnabled = false;

        // Tunnel: the popup's keys are decided before the text area interprets them.
        editor.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        editor.AddHandler(InputElement.TextInputEvent, OnTextInput, RoutingStrategies.Tunnel);
        editor.TextArea.Caret.PositionChanged += (_, _) => Refilter();
    }

    /// <summary>Closes the popup and forgets its list.</summary>
    public void Dismiss()
    {
        _source = null;
        _shown = [];
        Close();
    }

    /// <summary>Shows <paramref name="list"/> at the caret, filtered by the text typed since its word began. An empty or fully filtered list shows nothing.</summary>
    public void Show(CompletionList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (_editor.Session is not { } session || list.Items.Count == 0)
        {
            return;
        }

        _source = list;
        _requestedPrefix = Prefix(session.Selection.Caret, list.ReplaceStart);
        Refilter();
        if (_shown.Count > 0)
        {
            var point = EditorPlacement.At(_editor, session.Selection.Caret);
            HorizontalOffset = point.X;
            VerticalOffset = point.Y;
            if (!IsOpen)
            {
                Open();
            }
        }
    }

    private void Refilter()
    {
        if (_changing || _source is not { } source || _editor.Session is not { } session)
        {
            return;
        }

        var caret = session.Selection.Caret;
        if (caret < source.ReplaceStart)
        {
            Dismiss();
            return;
        }

        var prefix = Prefix(caret, source.ReplaceStart);
        _shown = source.Items.Where(entry => entry.Label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (_shown.Count == 0)
        {
            Dismiss();
            return;
        }

        _items.ItemsSource = _shown.Select(entry => entry.Detail is null ? entry.Label : $"{entry.Label}  {entry.Detail}").ToList();
        _items.SelectedIndex = 0;
        if (source.IsIncomplete && prefix != _requestedPrefix)
        {
            _requestedPrefix = prefix;
            _ = _refetch();
        }
    }

    private string Prefix(int caret, int start) => _editor.Session!.Mirror.Snapshot.GetText(start, caret - start);

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsOpen)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                Move(1);
                e.Handled = true;
                break;
            case Key.Up:
                Move(-1);
                e.Handled = true;
                break;
            case Key.Enter or Key.Tab:
                AcceptSelected();
                e.Handled = true;
                break;
            case Key.Escape:
                Dismiss();
                e.Handled = true;
                break;
        }
    }

    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (!IsOpen || e.Text is not { Length: > 0 } text || _items.SelectedIndex < 0)
        {
            return;
        }

        // A commit character accepts the selected entry and is written after it, in one edit; the character is handled
        // here, so the text area does not insert it a second time. Other text goes on into the editor and refilters on
        // the caret move.
        if (_shown[_items.SelectedIndex].CommitCharacters.Contains(text))
        {
            AcceptSelected(text);
            e.Handled = true;
        }
    }

    private void Move(int step)
    {
        var count = _shown.Count;
        _items.SelectedIndex = (_items.SelectedIndex + step + count) % count;
    }

    private void AcceptSelected(string suffix = "")
    {
        if (_source is not { } source || _editor.Session is not { } session || _items.SelectedIndex < 0)
        {
            return;
        }

        var entry = _shown[_items.SelectedIndex];
        _changing = true;
        try
        {
            session.Select(new TextSelection(source.ReplaceStart, session.Selection.Caret));
            session.InsertText(entry.InsertText + suffix);
        }
        finally
        {
            _changing = false;
        }

        Dismiss();
        _editor.TextArea.Caret.BringCaretToView();
    }

    private static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';
}
