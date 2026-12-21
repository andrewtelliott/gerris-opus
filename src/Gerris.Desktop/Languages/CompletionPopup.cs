using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit.Editing;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;
using Gerris.Languages.Lsp;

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
    // Indexes into the source list's entries, for the entries the filter currently allows.
    private List<int> _shown = [];
    private string? _requestedPrefix;
    private long? _refetchVersion;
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
        if (_editor.Session is not { } session || list.Entries.Count == 0)
        {
            return;
        }

        _source = list;
        _refetchVersion = null;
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
        _shown = Enumerable.Range(0, source.Entries.Count)
            .Where(i => source.Entries[i].Label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (_shown.Count == 0)
        {
            Dismiss();
            return;
        }

        _items.ItemsSource = _shown.Select(i => source.Entries[i]).Select(entry => entry.Detail is null ? entry.Label : $"{entry.Label}  {entry.Detail}").ToList();
        _items.SelectedIndex = 0;

        // A list is stale once the document has moved past its version: accepting it would fail, so it is requested
        // again at the caret, once per version. An incomplete list is also requested again as the filter changes.
        var version = session.Document.Version.Value;
        if ((source.IsIncomplete && prefix != _requestedPrefix) || (source.Version != version && _refetchVersion != version))
        {
            _requestedPrefix = prefix;
            _refetchVersion = version;
            _ = _refetch();
        }
    }

    /// <summary>The entry the popup has selected, or null when none is.</summary>
    private CompletionEntry? Selected => _source is { } source && _items.SelectedIndex >= 0 ? source.Entries[_shown[_items.SelectedIndex]] : null;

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
        if (!IsOpen || e.Text is not { Length: > 0 } text || Selected is not { } entry)
        {
            return;
        }

        // A commit character accepts the selected entry and is written after it, in one edit; the character is handled
        // here, so the text area does not insert it a second time. Other text goes on into the editor and refilters on
        // the caret move.
        if (entry.CommitCharacters.Contains(text))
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

        // A list at the document's version goes through the completion application: its additional edits and snippet
        // placeholders apply in one undo step. A list the typing has moved past still accepts a plain entry over the
        // word typed since its start; any other entry inserts nothing and the refetch supplies a fresh list.
        var index = _shown[_items.SelectedIndex];
        session.Mirror.Flush();
        var result = source.Version == session.Document.Version.Value
            ? LanguageFeatures.ApplyCompletion(session.Document, source, index)
            : LanguageFeatures.ApplyStaleCompletion(session.Document, source, index, session.Selection.Caret);
        Dismiss();
        if (!result.IsSuccess)
        {
            return;
        }

        var applied = result.Value;
        _changing = true;
        try
        {
            session.Mirror.Flush();
            var placeholder = applied.Placeholders.Count > 0 ? applied.Placeholders[0] : TextRange.Caret(applied.CaretOffset);
            session.Select(new TextSelection(placeholder.Start, placeholder.End));
            if (suffix.Length > 0)
            {
                // The commit character goes at the caret, not over a selected placeholder.
                session.Select(new TextSelection(applied.CaretOffset, applied.CaretOffset));
                session.InsertText(suffix);
            }
        }
        finally
        {
            _changing = false;
        }

        _editor.TextArea.Caret.BringCaretToView();
    }

    private static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';
}
