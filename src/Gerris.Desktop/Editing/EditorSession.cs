using Gerris.Core.Documents;
using Document = Gerris.Core.Documents.Document;

namespace Gerris.Desktop.Editing;

/// <summary>
/// One editor's view of one core <see cref="Document"/>: the mirror that displays it and the single selection the
/// user edits with (one caret, one anchor; there is no multicursor state). Every edit is computed against the
/// mirrored version and committed to the core with that version; the text reaches the screen only as the replay
/// of the committed change. UI thread only.
/// </summary>
internal sealed class EditorSession : IDisposable
{
    /// <summary>Retries when another thread commits between reading the mirror and committing (each retry replays that commit first).</summary>
    private const int MaxAttempts = 32;

    /// <summary>Tab stops for vertical caret movement; AvaloniaEdit renders tabs at this width by default.</summary>
    private const int TabWidth = 4;

    private (DocumentVersion Version, TextSelection Selection)? _own;
    private int? _column;

    public EditorSession(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
        Mirror = new DocumentMirror(document);
        Mirror.Replayed += OnReplayed;
    }

    public Document Document { get; }

    public DocumentMirror Mirror { get; }

    /// <summary>
    /// The selection, in offsets of <see cref="DocumentMirror.Version"/> (what the user sees). Both ends always
    /// stand on valid caret positions (<see cref="TextBoundaries"/>).
    /// </summary>
    public TextSelection Selection { get; private set; }

    /// <summary>Raised whenever <see cref="Selection"/> was set or the text under it was replayed.</summary>
    public event Action? SelectionChanged;

    /// <summary>Sets the selection; ends outside the text or inside a character are moved to the nearest valid position before them.</summary>
    public void Select(TextSelection selection)
    {
        _column = null;
        Selection = Normalize(selection);
        SelectionChanged?.Invoke();
    }

    /// <summary>Moves the caret, or with <paramref name="extend"/> only the caret end of the selection.</summary>
    /// <param name="pageLines">Lines per page for <see cref="CaretMotion.PageUp"/> and <see cref="CaretMotion.PageDown"/>.</param>
    public void Move(CaretMotion motion, bool extend = false, int pageLines = 1)
    {
        Selection = CaretMotions.Move(Mirror.Snapshot, Selection, motion, extend, pageLines, TabWidth, ref _column);
        SelectionChanged?.Invoke();
    }

    public void SelectAll() => Select(new TextSelection(0, Mirror.Snapshot.Length));

    /// <summary>Replaces the selection with <paramref name="text"/> (typing). False when nothing was committed.</summary>
    public bool InsertText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Commit(Keystroke.Text, text);
    }

    /// <summary>Replaces the selection with the document's own line terminator (Enter).</summary>
    public bool InsertNewline() => Commit(Keystroke.Text, Document.Format.NewlineText);

    /// <summary>Removes the selection, or the character in front of the caret. False when there was nothing to remove.</summary>
    public bool Backspace() => Commit(Keystroke.Backspace);

    /// <summary>Removes the selection, or the character behind the caret. False when there was nothing to remove.</summary>
    public bool DeleteForward() => Commit(Keystroke.Delete);

    public void Dispose()
    {
        Mirror.Replayed -= OnReplayed;
        Mirror.Dispose();
    }

    private bool Commit(Keystroke keystroke, string text = "")
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            Mirror.Flush();
            var edit = keystroke switch
            {
                Keystroke.Backspace => TextEditing.Backspace(Mirror.Snapshot, Selection),
                Keystroke.Delete => TextEditing.Delete(Mirror.Snapshot, Selection),
                _ => TextEditing.Insert(Selection, text),
            };
            if (edit is null)
            {
                return false;
            }

            var committed = Document.ApplyEdits(Mirror.Version, [edit]);
            if (committed.IsSuccess)
            {
                _own = (committed.Value.NewVersion, TextSelection.At(TextEditing.CaretAfter(edit)));
                Mirror.Flush();
                return true;
            }
        }

        return false;
    }

    private void OnReplayed(DocumentChange change)
    {
        _column = null;
        if (_own is { } own && own.Version == change.NewVersion)
        {
            Selection = own.Selection;
            _own = null;
        }
        else
        {
            // Someone else's change (MCP, undo from the core, reload): keep the selection on the same text.
            Selection = Normalize(change.Reason == ChangeReason.Reload ? Selection : Selection.After(change.Edits));
        }

        SelectionChanged?.Invoke();
    }

    private enum Keystroke
    {
        Text,
        Backspace,
        Delete,
    }

    private TextSelection Normalize(TextSelection selection)
    {
        var text = Mirror.Snapshot;
        return new TextSelection(TextBoundaries.Snap(text, selection.Anchor), TextBoundaries.Snap(text, selection.Caret));
    }
}
