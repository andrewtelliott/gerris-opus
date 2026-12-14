using System.Collections.Concurrent;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using Gerris.Core.Documents;
using Gerris.Core.Text;
using Document = Gerris.Core.Documents.Document;

namespace Gerris.Desktop.Editing;

/// <summary>
/// Keeps an AvaloniaEdit <see cref="TextDocument"/> equal to the authoritative core <see cref="Document"/>
/// (G-005/G-011: the core buffer is the only storage, the control's document is a display copy). Text is copied
/// once on creation; after that every committed core change (edits, undo, redo, reload, from any thread) is
/// replayed on the UI thread in commit order at the cost of the edit. Nothing flows back: the mirror never reads
/// the control's document to write the core.
/// </summary>
internal sealed class DocumentMirror : IDisposable
{
    private readonly Document _document;
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly ConcurrentQueue<(DocumentChange Change, TextSnapshot After)> _pending = new();
    private int _flushPosted;
    private bool _disposed;

    public DocumentMirror(Document document)
    {
        _dispatcher.VerifyAccess();
        _document = document;

        // Subscribe before reading: a change committed in between is queued and then skipped as already included.
        document.Changed += OnCommitted;
        (Version, Snapshot) = document.Current;
        Text = new TextDocument(Snapshot.GetText());
        Text.UndoStack.SizeLimit = 0;
    }

    /// <summary>The display copy. Its own undo stack keeps nothing: history lives in the core document only.</summary>
    public TextDocument Text { get; }

    /// <summary>The core version <see cref="Text"/> currently shows.</summary>
    public DocumentVersion Version { get; private set; }

    /// <summary>The core text at <see cref="Version"/> (immutable, so it can be read without touching the control).</summary>
    public TextSnapshot Snapshot { get; private set; }

    /// <summary>True while a change is being written into <see cref="Text"/>.</summary>
    public bool IsReplaying { get; private set; }

    /// <summary>Raised on the UI thread after each change has been replayed (<see cref="Version"/> is already the new one).</summary>
    public event Action<DocumentChange>? Replayed;

    /// <summary>Replays every change committed so far. UI thread only; a change committed on this thread is visible when this returns.</summary>
    public void Flush()
    {
        _dispatcher.VerifyAccess();

        // Cleared first: a commit that arrives while this loop is ending posts a new flush instead of being stranded.
        Volatile.Write(ref _flushPosted, 0);
        while (!IsReplaying && !_disposed && _pending.TryDequeue(out var committed))
        {
            if (committed.Change.NewVersion > Version)
            {
                Replay(committed.Change, committed.After);
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _document.Changed -= OnCommitted;
        _pending.Clear();
    }

    /// <summary>Runs on the committing thread while the document's write lock is held: record and leave.</summary>
    private void OnCommitted(DocumentChange change)
    {
        _pending.Enqueue((change, _document.Snapshot));
        if (Interlocked.Exchange(ref _flushPosted, 1) == 0)
        {
            _dispatcher.Post(Flush);
        }
    }

    private void Replay(DocumentChange change, TextSnapshot after)
    {
        IsReplaying = true;
        try
        {
            // One update for the whole batch; last edit first, so the old-version offsets of earlier edits stay valid.
            Text.BeginUpdate();
            try
            {
                for (var i = change.Edits.Count - 1; i >= 0; i--)
                {
                    var edit = change.Edits[i];
                    if (!edit.Range.IsEmpty || edit.NewText.Length > 0)
                    {
                        Text.Replace(edit.Range.Start, edit.Range.Length, edit.NewText);
                    }
                }
            }
            finally
            {
                Text.EndUpdate();
            }
        }
        finally
        {
            IsReplaying = false;
        }

        Version = change.NewVersion;
        Snapshot = after;
        Replayed?.Invoke(change);
    }
}
