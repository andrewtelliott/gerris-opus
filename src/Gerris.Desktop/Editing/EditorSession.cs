using System.Text;
using Gerris.Core.Documents;
using Document = Gerris.Core.Documents.Document;

namespace Gerris.Desktop.Editing;

/// <summary>
/// One editor's view of one core <see cref="Document"/>: the mirror that displays it and the single selection the
/// user edits with (one caret, one anchor; there is no multicursor state). Every edit is computed against the
/// mirrored version and committed to the core with that version; the text reaches the screen only as the replay
/// of the committed change. UI thread only.
/// </summary>
internal sealed partial class EditorSession : IDisposable
{
    /// <summary>Retries when another thread commits between reading the mirror and committing (each retry replays that commit first).</summary>
    private const int MaxAttempts = 32;

    /// <summary>Tab stops for vertical caret movement; AvaloniaEdit renders tabs at this width by default.</summary>
    private const int TabWidth = 4;

    private readonly ITextClipboard _clipboard;

    /// <summary>The version this session's own pending commit produced, and where its caret goes once that version is replayed.</summary>
    private (DocumentVersion Version, int Caret)? _own;

    /// <summary>The visual column vertical caret moves aim for.</summary>
    private int? _column;
    private bool _disposed;

    public EditorSession(Document document, ITextClipboard clipboard)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(clipboard);
        _clipboard = clipboard;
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

    /// <summary>
    /// Replaces the selection with the document's own line terminator and the new line's indentation (Enter, see
    /// <see cref="AutoIndent"/>), as one undo step.
    /// </summary>
    public bool InsertNewline()
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            Mirror.Flush();
            var (edit, caret) = AutoIndent.Newline(Mirror.Snapshot, Selection, Document.Format.NewlineText, Language?.Indentation);
            var committed = Document.ApplyEdits(Mirror.Version, [edit]);
            if (committed.IsSuccess)
            {
                _own = (committed.Value.NewVersion, caret);
                Mirror.Flush();
                return true;
            }
        }

        return false;
    }

    /// <summary>Removes the selection, or the character in front of the caret. False when there was nothing to remove.</summary>
    public bool Backspace() => Commit(Keystroke.Backspace);

    /// <summary>Removes the selection, or the character behind the caret. False when there was nothing to remove.</summary>
    public bool DeleteForward() => Commit(Keystroke.Delete);

    /// <summary>
    /// Undoes the latest step of the document's history. The history is the core document's: it holds this
    /// editor's edits and everyone else's (MCP, replace, other views) in commit order. False when it is empty.
    /// </summary>
    public bool Undo() => Revert(undo: true);

    /// <summary>Re-applies the step undone last, whoever undid it. False when there is none.</summary>
    public bool Redo() => Revert(undo: false);

    /// <summary>Puts the selected text on the clipboard. False when nothing is selected (the clipboard is left alone) or the clipboard refused.</summary>
    public Task<bool> CopyAsync() =>
        Selection.IsEmpty ? Task.FromResult(false) : _clipboard.SetTextAsync(Mirror.Snapshot.GetText(Selection.Range));

    /// <summary>
    /// Copies the selected text and then removes it. Nothing is removed unless the clipboard took the text, or if
    /// the text or the selection changed while the clipboard was busy (what would be removed is no longer what was copied).
    /// </summary>
    public async Task<bool> CutAsync()
    {
        var selection = Selection;
        var version = Mirror.Version;
        if (selection.IsEmpty || !await _clipboard.SetTextAsync(Mirror.Snapshot.GetText(selection.Range)))
        {
            return false;
        }

        return !_disposed && Mirror.Version == version && Selection == selection && Commit(Keystroke.Delete);
    }

    /// <summary>
    /// Replaces the selection with the clipboard's text, its line breaks converted to the document's terminator so
    /// that pasting never mixes terminators. False when the clipboard holds no text.
    /// </summary>
    public async Task<bool> PasteAsync()
    {
        var text = await _clipboard.GetTextAsync();
        return !_disposed && !string.IsNullOrEmpty(text) && Commit(Keystroke.Text, WithDocumentNewlines(text));
    }

    public void Dispose()
    {
        _disposed = true;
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
                _own = (committed.Value.NewVersion, TextEditing.CaretAfter(edit));
                Mirror.Flush();
                return true;
            }
        }

        return false;
    }

    private bool Revert(bool undo)
    {
        Mirror.Flush();
        var reverted = undo ? Document.Undo() : Document.Redo();
        if (!reverted.IsSuccess)
        {
            return false;
        }

        // The caret goes behind the last piece of text the step restored or removed (edits are sorted, in old offsets).
        var edits = reverted.Value.Edits;
        var caret = TextEditing.CaretAfter(edits[^1]);
        for (var i = 0; i < edits.Count - 1; i++)
        {
            caret += edits[i].NewText.Length - edits[i].Range.Length;
        }

        _own = (reverted.Value.NewVersion, caret);
        Mirror.Flush();
        return true;
    }

    private void OnReplayed(DocumentChange change)
    {
        _column = null;
        if (_own is { } own && own.Version == change.NewVersion)
        {
            // Behind the new text, also when that text merged with what follows it (a letter typed in front of a combining mark).
            var text = Mirror.Snapshot;
            Selection = TextSelection.At(TextBoundaries.IsBoundary(text, own.Caret) ? own.Caret : TextBoundaries.Next(text, own.Caret));
            _own = null;
        }
        else
        {
            // Someone else's change (MCP, undo from the core, reload): keep the selection on the same text.
            Selection = Normalize(change.Reason == ChangeReason.Reload ? Selection : Selection.After(change.Edits));
        }

        SelectionChanged?.Invoke();
    }

    /// <summary>CR LF, lone CR and lone LF (the line breaks the core knows) each become the document's terminator.</summary>
    private string WithDocumentNewlines(string text)
    {
        if (text.AsSpan().IndexOfAny('\r', '\n') < 0)
        {
            return text;
        }

        var newline = Document.Format.NewlineText;
        var converted = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var unit = text[i];
            if (unit is not ('\r' or '\n'))
            {
                converted.Append(unit);
                continue;
            }

            converted.Append(newline);
            if (unit == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
            }
        }

        return converted.ToString();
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
