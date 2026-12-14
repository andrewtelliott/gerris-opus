using Gerris.Core.Documents;
using Document = Gerris.Core.Documents.Document;

namespace Gerris.Desktop.Editing;

/// <summary>
/// One editor's view of one core <see cref="Document"/>: the mirror that displays it and the single selection the
/// user edits with. Every edit is computed against the mirrored version and committed to the core with that version;
/// the text reaches the screen only as the replay of the committed change. UI thread only.
/// </summary>
internal sealed class EditorSession : IDisposable
{
    /// <summary>Retries when another thread commits between reading the mirror and committing (each retry replays that commit first).</summary>
    private const int MaxAttempts = 32;

    private (DocumentVersion Version, TextSelection Selection)? _own;

    public EditorSession(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
        Mirror = new DocumentMirror(document);
        Mirror.Replayed += OnReplayed;
    }

    public Document Document { get; }

    public DocumentMirror Mirror { get; }

    /// <summary>The selection, in offsets of <see cref="DocumentMirror.Version"/> (what the user sees).</summary>
    public TextSelection Selection { get; private set; }

    /// <summary>Raised whenever <see cref="Selection"/> was set or the text under it was replayed.</summary>
    public event Action? SelectionChanged;

    public void Select(TextSelection selection)
    {
        Selection = Normalize(selection);
        SelectionChanged?.Invoke();
    }

    /// <summary>Replaces the selection with <paramref name="text"/> (typing). False when nothing was committed.</summary>
    public bool InsertText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length > 0 && Commit(text);
    }

    public void Dispose()
    {
        Mirror.Replayed -= OnReplayed;
        Mirror.Dispose();
    }

    private bool Commit(string text)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            Mirror.Flush();
            var edit = new TextEdit(Selection.Range, text);
            var committed = Document.ApplyEdits(Mirror.Version, [edit]);
            if (committed.IsSuccess)
            {
                _own = (committed.Value.NewVersion, TextSelection.At(edit.Range.Start + text.Length));
                Mirror.Flush();
                return true;
            }
        }

        return false;
    }

    private void OnReplayed(DocumentChange change)
    {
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

    private TextSelection Normalize(TextSelection selection)
    {
        var length = Mirror.Snapshot.Length;
        return new TextSelection(Math.Clamp(selection.Anchor, 0, length), Math.Clamp(selection.Caret, 0, length));
    }
}
