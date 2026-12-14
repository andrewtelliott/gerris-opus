using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Documents;

/// <summary>
/// An open document: the authoritative text buffer, its version and its on-disk format.
/// All mutations go through <see cref="ApplyEdits"/>, <see cref="Undo"/> or <see cref="Redo"/>: each is validated
/// against the expected version and applied atomically as exactly one new version, or rejected without any change.
/// Undo and redo are new versions too, so a version number never comes back. Once closed by its registry, every
/// mutation fails with <c>invalid_state</c> (reason <c>closed</c>); text and version stay readable.
/// </summary>
public sealed class Document
{
    private static long s_nextOrdinal;

    private readonly TextBuffer _buffer;
    private readonly Lock _gate = new();

    /// <summary>Global lock-acquisition order for multi-document commits (prevents deadlocks).</summary>
    private readonly long _ordinal = Interlocked.Increment(ref s_nextOrdinal);
    private readonly List<HistoryEntry> _undo = [];
    private readonly List<HistoryEntry> _redo = [];
    private DocumentVersion _version = DocumentVersion.Initial;
    private long _historyBytes;
    private long _stateId;
    private long _nextStateId;
    private long _savedStateId;
    private int _retainedSnapshots;
    private volatile bool _closed;

    /// <param name="undoLimitBytes">Cap on retained undo/redo history (UTF-16 bytes of recorded text plus per-edit overhead).</param>
    public Document(TextBuffer buffer, DocumentFormat format, long undoLimitBytes = DefaultUndoLimitBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(undoLimitBytes);
        _buffer = buffer;
        Format = format;
        UndoLimitBytes = undoLimitBytes;
    }

    public const long DefaultUndoLimitBytes = 32L * 1024 * 1024;

    public long UndoLimitBytes { get; }

    /// <summary>Bytes currently held by undo and redo history (always ≤ <see cref="UndoLimitBytes"/>).</summary>
    public long HistoryBytes
    {
        get
        {
            lock (_gate)
            {
                return _historyBytes;
            }
        }
    }

    public int UndoDepth
    {
        get
        {
            lock (_gate)
            {
                return _undo.Count;
            }
        }
    }

    /// <summary>
    /// True when the content is not the content last loaded or saved. Identity-based: every committed edit creates a
    /// new content state, undo/redo return to recorded states, so undoing back to the saved content clears it.
    /// </summary>
    public bool IsDirty
    {
        get
        {
            lock (_gate)
            {
                return _stateId != _savedStateId;
            }
        }
    }

    /// <summary>True once the registry closed this document: it accepts no further changes.</summary>
    public bool IsClosed => _closed;

    /// <summary>
    /// Marks the document closed, atomically with the dirty check: refused (<c>invalid_state</c>, reason
    /// <c>unsaved_changes</c>) while dirty unless <paramref name="discardDirty"/>. An edit either commits before this
    /// (and is seen as dirty) or fails afterwards; it can never land in a document that was reported closed.
    /// </summary>
    internal OperationResult<Unit> TryClose(bool discardDirty)
    {
        lock (_gate)
        {
            if (!_closed && !discardDirty && _stateId != _savedStateId)
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The document has unsaved changes.",
                    new Dictionary<string, string> { ["reason"] = "unsaved_changes" });
            }

            _closed = true;
            return OperationResult.Success(Unit.Value);
        }
    }

    /// <summary>Raised (under the write lock, in order) when <see cref="IsDirty"/> flips.</summary>
    public event Action<bool>? DirtyChanged;

    /// <summary>Version, text and content identity read together; a save writes this snapshot and then calls <see cref="MarkSaved"/>.</summary>
    public SavePoint CaptureSavePoint()
    {
        lock (_gate)
        {
            return new SavePoint(_version, _buffer.Snapshot, _stateId);
        }
    }

    /// <summary>Records that the content captured in <paramref name="savePoint"/> is now what is on disk.</summary>
    public void MarkSaved(SavePoint savePoint)
    {
        lock (_gate)
        {
            var wasDirty = _stateId != _savedStateId;
            _savedStateId = savePoint.ContentState;
            RaiseIfDirtyChanged(wasDirty);
        }
    }

    /// <summary>
    /// Raised after each committed change, on the committing thread and in commit order (handlers run while the
    /// document's write lock is held, so they must be quick: enqueue work, don't do it).
    /// </summary>
    public event Action<DocumentChange>? Changed;

    public DocumentFormat Format { get; set; }

    public DocumentVersion Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    public TextSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _buffer.Snapshot;
            }
        }
    }

    /// <summary>Leases the current version for a background consumer; dispose it when done.</summary>
    public DocumentSnapshot CaptureSnapshot()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _retainedSnapshots);
            return new DocumentSnapshot(this, _version, _buffer.Snapshot, Format);
        }
    }

    /// <summary>Snapshot leases not yet released (leak diagnostics).</summary>
    public int RetainedSnapshots => Volatile.Read(ref _retainedSnapshots);

    internal void ReleaseSnapshot() => Interlocked.Decrement(ref _retainedSnapshots);

    /// <summary>Current version and its text, read consistently.</summary>
    public (DocumentVersion Version, TextSnapshot Snapshot) Current
    {
        get
        {
            lock (_gate)
            {
                return (_version, _buffer.Snapshot);
            }
        }
    }

    public bool CanUndo
    {
        get
        {
            lock (_gate)
            {
                return _undo.Count > 0;
            }
        }
    }

    public bool CanRedo
    {
        get
        {
            lock (_gate)
            {
                return _redo.Count > 0;
            }
        }
    }

    /// <summary>
    /// Applies <paramref name="edits"/> (ranges in <paramref name="expectedVersion"/> coordinates) as one version.
    /// Fails with <c>stale_version</c> when the document moved on, or <c>invalid_argument</c> when a range lies
    /// outside the text, two ranges overlap, or two insertions share a position (their order would be ambiguous).
    /// A successful non-empty batch becomes one undo step and discards the redo history.
    /// </summary>
    public OperationResult<DocumentChange> ApplyEdits(DocumentVersion expectedVersion, IReadOnlyList<TextEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        lock (_gate)
        {
            return ApplyEditsLocked(expectedVersion, edits);
        }
    }

    /// <summary>
    /// Applies one batch to each of several distinct documents as a unit: every document's lock is taken (in a global
    /// order), every version and range is checked, and only if all pass is anything applied, one new version (and
    /// one undo step) per document. Otherwise nothing changes and <paramref name="failedIndex"/> names the batch at fault.
    /// </summary>
    internal static OperationResult<IReadOnlyList<DocumentChange>> CommitAll(
        IReadOnlyList<(Document Document, DocumentVersion Expected, IReadOnlyList<TextEdit> Edits)> batches, out int failedIndex)
    {
        failedIndex = -1;
        var order = Enumerable.Range(0, batches.Count).OrderBy(i => batches[i].Document._ordinal).ToArray();
        var entered = 0;
        try
        {
            foreach (var index in order)
            {
                batches[index].Document._gate.Enter();
                entered++;
            }

            for (var i = 0; i < batches.Count; i++)
            {
                var error = batches[i].Document.Check(batches[i].Expected, batches[i].Edits, out _);
                if (error is not null)
                {
                    failedIndex = i;
                    return OperationResult<IReadOnlyList<DocumentChange>>.Failure(error);
                }
            }

            var changes = new DocumentChange[batches.Count];
            for (var i = 0; i < batches.Count; i++)
            {
                changes[i] = batches[i].Document.ApplyEditsLocked(batches[i].Expected, batches[i].Edits).Value;
            }

            return OperationResult.Success<IReadOnlyList<DocumentChange>>(changes);
        }
        finally
        {
            for (var k = entered - 1; k >= 0; k--)
            {
                batches[order[k]].Document._gate.Exit();
            }
        }
    }

    /// <summary>Sorts a batch by position (the order <see cref="ValidateSorted"/> and application expect).</summary>
    internal static List<TextEdit> Sort(IReadOnlyList<TextEdit> edits) =>
        edits.OrderBy(e => e.Range.Start).ThenBy(e => e.Range.End).ToList();

    private OperationResult<DocumentChange> ApplyEditsLocked(DocumentVersion expectedVersion, IReadOnlyList<TextEdit> edits)
    {
        var wasDirty = _stateId != _savedStateId;
        var result = Commit(expectedVersion, edits, ChangeReason.Edit, out var inverse);
        if (result.IsSuccess && result.Value.Edits.Count > 0)
        {
            var before = _stateId;
            _stateId = ++_nextStateId;
            Record(new HistoryEntry(result.Value.Edits, inverse, before, _stateId));
            RaiseIfDirtyChanged(wasDirty);
        }

        return result;
    }

    /// <summary>Reverts the most recent edit batch as a new version.</summary>
    public OperationResult<DocumentChange> Undo()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return OperationResult<DocumentChange>.Failure(Closed());
            }

            if (_undo.Count == 0)
            {
                return OperationResult<DocumentChange>.Failure(ErrorCodes.InvalidState, "Nothing to undo.");
            }

            var entry = _undo[^1];
            var wasDirty = _stateId != _savedStateId;
            var result = Commit(_version, entry.Inverse, ChangeReason.Undo, out _);
            if (!result.IsSuccess)
            {
                return result; // nothing was applied: history and content identity must keep describing the text
            }

            _undo.RemoveAt(_undo.Count - 1);
            _redo.Add(entry);
            _stateId = entry.BeforeState;
            RaiseIfDirtyChanged(wasDirty);
            return result;
        }
    }

    /// <summary>Re-applies the most recently undone batch as a new version.</summary>
    public OperationResult<DocumentChange> Redo()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return OperationResult<DocumentChange>.Failure(Closed());
            }

            if (_redo.Count == 0)
            {
                return OperationResult<DocumentChange>.Failure(ErrorCodes.InvalidState, "Nothing to redo.");
            }

            var entry = _redo[^1];
            var wasDirty = _stateId != _savedStateId;
            var result = Commit(_version, entry.Forward, ChangeReason.Redo, out _);
            if (!result.IsSuccess)
            {
                return result;
            }

            _redo.RemoveAt(_redo.Count - 1);
            _undo.Add(entry);
            _stateId = entry.AfterState;
            RaiseIfDirtyChanged(wasDirty);
            return result;
        }
    }

    /// <summary>
    /// Replaces the whole content with freshly loaded disk content as one new version (<see cref="ChangeReason.Reload"/>).
    /// History is cleared and the new content becomes the saved state. Refused (<c>invalid_state</c>, reason
    /// <c>unsaved_changes</c>) while dirty unless <paramref name="discardChanges"/>; the check is atomic with the reload.
    /// </summary>
    internal OperationResult<DocumentChange> Reload(string text, DocumentFormat format, bool discardChanges)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return OperationResult<DocumentChange>.Failure(Closed());
            }

            var wasDirty = _stateId != _savedStateId;
            if (wasDirty && !discardChanges)
            {
                return OperationResult<DocumentChange>.Failure(ErrorCodes.InvalidState, "The document has unsaved changes; reload must discard them explicitly.",
                    new Dictionary<string, string> { ["reason"] = "unsaved_changes" });
            }

            var result = Commit(_version, [TextEdit.Replace(0, _buffer.Length, text)], ChangeReason.Reload, out _);
            _undo.Clear();
            _redo.Clear();
            _historyBytes = 0;
            _stateId = ++_nextStateId;
            _savedStateId = _stateId;
            Format = format;
            RaiseIfDirtyChanged(wasDirty);
            return result;
        }
    }

    /// <summary>Inserts the document's configured line terminator (never a hard-coded "\n").</summary>
    public OperationResult<DocumentChange> InsertNewline(int offset)
    {
        lock (_gate)
        {
            return ApplyEdits(_version, [TextEdit.Insert(offset, Format.NewlineText)]);
        }
    }

    /// <summary>
    /// Validates and applies one batch. For <see cref="ChangeReason.Edit"/>, <paramref name="inverse"/> receives the
    /// edits (in new-version coordinates) that restore the previous text; other reasons don't record history.
    /// Caller holds the lock.
    /// </summary>
    private OperationResult<DocumentChange> Commit(DocumentVersion expectedVersion, IReadOnlyList<TextEdit> edits, ChangeReason reason, out IReadOnlyList<TextEdit> inverse)
    {
        inverse = [];
        var error = Check(expectedVersion, edits, out var sorted);
        if (error is not null)
        {
            return OperationResult<DocumentChange>.Failure(error);
        }

        if (sorted.Count == 0)
        {
            return OperationResult.Success(new DocumentChange(_version, _version, [], reason));
        }

        if (reason == ChangeReason.Edit)
        {
            var before = _buffer.Snapshot;
            var restore = new List<TextEdit>(sorted.Count);
            var delta = 0;
            for (var i = 0; i < sorted.Count; i++)
            {
                var edit = sorted[i];
                if (i > 0 && edit.NewText.Length == 0 && sorted[i - 1].NewText.Length == 0 && sorted[i - 1].Range.End == edit.Range.Start)
                {
                    // Touching deletions collapse to one offset in the new text; their inverses would be two
                    // insertions at the same position (rejected as ambiguous), so they are restored as one.
                    restore[^1] = TextEdit.Replace(restore[^1].Range.Start, 0, restore[^1].NewText + before.GetText(edit.Range));
                }
                else
                {
                    restore.Add(TextEdit.Replace(edit.Range.Start + delta, edit.NewText.Length, before.GetText(edit.Range)));
                }

                delta += edit.NewText.Length - edit.Range.Length;
            }

            inverse = restore;
        }

        for (var i = sorted.Count - 1; i >= 0; i--)
        {
            _buffer.Replace(sorted[i].Range.Start, sorted[i].Range.Length, sorted[i].NewText);
        }

        var oldVersion = _version;
        _version = _version.Next();
        var change = new DocumentChange(oldVersion, _version, sorted, reason);
        Changed?.Invoke(change);
        return OperationResult.Success(change);
    }

    /// <summary>Null when <paramref name="edits"/> can be applied to the current version. Caller holds the lock.</summary>
    private OperationError? Check(DocumentVersion expectedVersion, IReadOnlyList<TextEdit> edits, out List<TextEdit> sorted)
    {
        sorted = Sort(edits);
        if (_closed)
        {
            return Closed();
        }

        if (expectedVersion != _version)
        {
            return new OperationError(ErrorCodes.StaleVersion,
                $"Edits were made against version {expectedVersion} but the document is at version {_version}.",
                new Dictionary<string, string> { ["expected"] = expectedVersion.ToString(), ["actual"] = _version.ToString() });
        }

        var validation = ValidateSorted(sorted, _buffer.Length);
        return validation is null ? null : new OperationError(ErrorCodes.InvalidArgument, validation);
    }

    private static OperationError Closed() =>
        new(ErrorCodes.InvalidState, "The document is closed.", new Dictionary<string, string> { ["reason"] = "closed" });

    /// <summary>Null when the sorted edits all fit in a text of <paramref name="length"/> and do not overlap.</summary>
    internal static string? ValidateSorted(List<TextEdit> sorted, int length)
    {
        for (var i = 0; i < sorted.Count; i++)
        {
            var range = sorted[i].Range;
            if (!range.FitsIn(length))
            {
                return $"Edit range {range} is outside the document (length {length}).";
            }

            if (i == 0)
            {
                continue;
            }

            var previous = sorted[i - 1].Range;
            if (previous.Overlaps(range) || (previous.IsEmpty && range.IsEmpty && previous.Start == range.Start) || previous.End > range.Start)
            {
                return $"Edit ranges {previous} and {range} overlap or share an insertion point.";
            }
        }

        return null;
    }

    /// <summary>
    /// Pushes a new undo step, drops redo, then evicts the oldest steps until the cap holds. A step that alone
    /// exceeds the cap cannot be kept; because older inverse edits would no longer line up with the text, the whole
    /// history is cleared (that edit is simply not undoable).
    /// </summary>
    private void Record(HistoryEntry entry)
    {
        foreach (var dropped in _redo)
        {
            _historyBytes -= dropped.Bytes;
        }

        _redo.Clear();
        if (entry.Bytes > UndoLimitBytes)
        {
            _undo.Clear();
            _historyBytes = 0;
            return;
        }

        _undo.Add(entry);
        _historyBytes += entry.Bytes;
        while (_historyBytes > UndoLimitBytes)
        {
            _historyBytes -= _undo[0].Bytes;
            _undo.RemoveAt(0);
        }
    }

    private void RaiseIfDirtyChanged(bool wasDirty)
    {
        var isDirty = _stateId != _savedStateId;
        if (isDirty != wasDirty)
        {
            DirtyChanged?.Invoke(isDirty);
        }
    }

    /// <summary>One undoable batch: the edits as applied (old coordinates), their inverse (new coordinates), and the content states it connects.</summary>
    private sealed record HistoryEntry(IReadOnlyList<TextEdit> Forward, IReadOnlyList<TextEdit> Inverse, long BeforeState, long AfterState)
    {
        private const int PerEditOverheadBytes = 48;

        public long Bytes { get; } =
            Forward.Sum(e => (long)e.NewText.Length * 2 + PerEditOverheadBytes) + Inverse.Sum(e => (long)e.NewText.Length * 2 + PerEditOverheadBytes);
    }
}
