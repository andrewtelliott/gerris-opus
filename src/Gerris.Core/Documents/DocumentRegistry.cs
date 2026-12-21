using System.Collections.Concurrent;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Core.Documents;

/// <summary>An open document in the workspace: identity, canonical location, live content and disk state.</summary>
public sealed class OpenDocument(DocumentId id, ResolvedPath location, Document document, LoadMode mode, FileStamp diskStamp)
{
    /// <summary>Canonical identity; changes only through <see cref="DocumentRegistry.SaveAs"/>.</summary>
    public DocumentId Id { get; internal set; } = id;

    public ResolvedPath Location { get; internal set; } = location;

    public Document Document { get; } = document;

    public LoadMode Mode { get; internal set; } = mode;

    /// <summary>Disk state when last loaded or saved (conflict detection, G-042).</summary>
    public FileStamp DiskStamp { get; internal set; } = diskStamp;

    private int _closeAnnounced;

    /// <summary>True for exactly one caller: two closes racing on this document can both succeed, but only one announces it.</summary>
    internal bool ClaimCloseAnnouncement() => Interlocked.Exchange(ref _closeAnnounced, 1) == 0;
}

/// <summary>What closing a document with unsaved changes should do.</summary>
public enum DirtyClosePolicy
{
    Reject,
    Discard,
    Save,
}

/// <summary>
/// The workspace's single set of open documents. Every spelling of a file (relative, absolute, different case on a
/// case-insensitive volume, through an internal link) resolves to one canonical <see cref="DocumentId"/>, and
/// opening an already-open document returns the same live buffer and version without reading the disk again,
/// even when UI and MCP open it concurrently.
/// </summary>
public sealed class DocumentRegistry
{
    /// <summary>Result of a save-as reservation whose save failed; <see cref="Open"/> retries past it.</summary>
    private static readonly OperationError ReservationReleased = new(ErrorCodes.InvalidState, "A save-as to this path did not complete.");

    private readonly ConcurrentDictionary<DocumentId, Lazy<OperationResult<OpenDocument>>> _documents = new();
    private readonly Func<string, LoadLimits, OperationResult<LoadedDocument>> _load;
    private readonly LoadLimits _limits;

    public DocumentRegistry(WorkspaceRoot root, LoadLimits? limits = null, Func<string, LoadLimits, OperationResult<LoadedDocument>>? load = null)
    {
        Root = root;
        _limits = limits ?? LoadLimits.Default;
        _load = load ?? DocumentLoader.Load;
    }

    public WorkspaceRoot Root { get; }

    /// <summary>
    /// Raised once for each document that was closed (by any client, a workspace close included), after it left the
    /// registry, on the closing thread. The registry holds no lock here: handlers may call back into it.
    /// </summary>
    public event Action<OpenDocument>? Closed;

    /// <summary>
    /// Raised once for each document loaded from disk by <see cref="Open"/>, on the opening thread, after it joined the
    /// registry. Not raised for a move (save-as, rename), which keeps the same live document.
    /// </summary>
    public event Action<OpenDocument>? Opened;

    /// <summary>
    /// Raised once for each successful write of a document by <see cref="Save"/> or <see cref="SaveAs"/> (any client,
    /// save-all included), on the saving thread, after the file was written and the document marked saved. The save point
    /// is the text that reached the disk. The registry holds no lock here.
    /// </summary>
    public event Action<OpenDocument, SavePoint>? Saved;

    public IReadOnlyList<OpenDocument> OpenDocuments =>
        [.. _documents.Values.Where(l => l.IsValueCreated && l.Value.IsSuccess && !l.Value.Value.Document.IsClosed).Select(l => l.Value.Value).OrderBy(d => d.Id.Path)];

    public OperationResult<OpenDocument> Open(string path)
    {
        var resolved = Root.Resolve(path);
        if (!resolved.IsSuccess)
        {
            return OperationResult<OpenDocument>.Failure(resolved.Error);
        }

        var id = DocumentId.For(resolved.Value.Relative, Root.Rules);
        while (true)
        {
            var fresh = new Lazy<OperationResult<OpenDocument>>(
                () => LoadEntry(id, resolved.Value), LazyThreadSafetyMode.ExecutionAndPublication);
            var entry = _documents.GetOrAdd(id, fresh);
            var result = entry.Value;
            if (result.IsSuccess && !result.Value.Document.IsClosed)
            {
                // Only the call that published this load announces it, once it is complete (outside the Lazy).
                if (ReferenceEquals(entry, fresh))
                {
                    Opened?.Invoke(result.Value);
                }

                return result;
            }

            // Failed loads are not cached: a later open retries (the file may have been fixed or created).
            // Neither is a document a concurrent Close just closed: it is about to leave, so load afresh.
            _documents.TryRemove(new KeyValuePair<DocumentId, Lazy<OperationResult<OpenDocument>>>(id, entry));
            if (result.IsSuccess)
            {
                continue;
            }

            if (!ReferenceEquals(result.Error, ReservationReleased))
            {
                return result;
            }
        }
    }

    public OpenDocument? Find(DocumentId id) =>
        _documents.TryGetValue(id, out var entry) && entry.IsValueCreated && entry.Value.IsSuccess && !entry.Value.Value.Document.IsClosed
            ? entry.Value.Value
            : null;

    public OpenDocument? Find(string path)
    {
        var resolved = Root.Resolve(path);
        return resolved.IsSuccess ? Find(DocumentId.For(resolved.Value.Relative, Root.Rules)) : null;
    }

    /// <summary>
    /// Closes a document. A clean document always closes. A dirty one follows <paramref name="whenDirty"/>:
    /// <see cref="DirtyClosePolicy.Reject"/> refuses (<c>invalid_state</c>, reason <c>unsaved_changes</c>),
    /// <see cref="DirtyClosePolicy.Discard"/> drops the changes, <see cref="DirtyClosePolicy.Save"/> saves first and
    /// stays open if the save fails (or the document was edited while saving). The dirty check and the close are one
    /// atomic step (<see cref="Document.TryClose"/>): an edit racing the close either lands first and is honored by
    /// the policy, or fails with <c>invalid_state</c> (reason <c>closed</c>); it is never silently dropped.
    /// </summary>
    public OperationResult<Unit> Close(DocumentId id, DirtyClosePolicy whenDirty = DirtyClosePolicy.Reject)
    {
        var open = Find(id);
        if (open is null)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.NotFound, $"'{id}' is not open.");
        }

        if (whenDirty is not (DirtyClosePolicy.Reject or DirtyClosePolicy.Discard or DirtyClosePolicy.Save))
        {
            throw new ArgumentOutOfRangeException(nameof(whenDirty), whenDirty, null);
        }

        if (whenDirty == DirtyClosePolicy.Save && open.Document.IsDirty)
        {
            var saved = Save(id);
            if (!saved.IsSuccess)
            {
                return OperationResult<Unit>.Failure(saved.Error);
            }
        }

        if (!open.Document.TryClose(discardDirty: whenDirty == DirtyClosePolicy.Discard).IsSuccess)
        {
            return UnsavedChanges(open);
        }

        // Remove this document's own entry only: a concurrent Open may already have replaced it with a fresh load.
        if (_documents.TryGetValue(open.Id, out var entry) && entry.IsValueCreated && entry.Value.IsSuccess && ReferenceEquals(entry.Value.Value, open))
        {
            _documents.TryRemove(new KeyValuePair<DocumentId, Lazy<OperationResult<OpenDocument>>>(open.Id, entry));
        }

        if (open.ClaimCloseAnnouncement())
        {
            Closed?.Invoke(open);
        }

        return OperationResult.Success(Unit.Value);
    }

    /// <summary>
    /// Atomically writes the document's current content to its file. Refuses (<c>conflict</c>) when the file changed
    /// on disk since load/last save, unless <paramref name="force"/>. On success the document is no longer dirty
    /// (unless edited while saving).
    /// </summary>
    public OperationResult<FileStamp> Save(DocumentId id, bool force = false)
    {
        var open = Find(id);
        if (open is null)
        {
            return OperationResult<FileStamp>.Failure(ErrorCodes.NotFound, $"'{id}' is not open.");
        }

        if (open.Location.Relative.GitMetadataProblem() is { } gitProblem)
        {
            return OperationResult<FileStamp>.Failure(gitProblem);
        }

        var savePoint = open.Document.CaptureSavePoint();
        var saved = DocumentSaver.Save(open.Location.Absolute.Value, savePoint, open.Document.Format, open.DiskStamp, force);
        if (saved.IsSuccess)
        {
            open.DiskStamp = saved.Value;
            open.Document.MarkSaved(savePoint);
            Saved?.Invoke(open, savePoint);
        }

        return saved;
    }

    /// <summary>
    /// Writes the document to <paramref name="newPath"/> (inside the workspace) and moves its identity there: the
    /// same <see cref="OpenDocument"/> and live <see cref="Document"/> (version, undo history) answer to the new path,
    /// and the old path is no longer open. An existing target file is refused unless <paramref name="overwrite"/>;
    /// a target that is itself open is always refused. On failure nothing changes.
    /// </summary>
    public OperationResult<OpenDocument> SaveAs(DocumentId id, string newPath, bool overwrite = false)
    {
        var open = Find(id);
        if (open is null)
        {
            return OperationResult<OpenDocument>.Failure(ErrorCodes.NotFound, $"'{id}' is not open.");
        }

        var target = Root.Resolve(newPath);
        if (!target.IsSuccess)
        {
            return OperationResult<OpenDocument>.Failure(target.Error);
        }

        if (target.Value.Relative.GitMetadataProblem() is { } gitProblem)
        {
            return OperationResult<OpenDocument>.Failure(gitProblem);
        }

        var newId = DocumentId.For(target.Value.Relative, Root.Rules);
        if (newId == id)
        {
            var saved = Save(id);
            return saved.IsSuccess ? OperationResult.Success(open) : OperationResult<OpenDocument>.Failure(saved.Error);
        }

        SavePoint? savedPoint = null;
        var relocated = Relocate([(open, target.Value.Relative)], () =>
        {
            var path = target.Value.Absolute.Value;
            var savePoint = open.Document.CaptureSavePoint();
            FileStamp? existing = overwrite && File.Exists(path) ? FileStamp.Of(new FileInfo(path)) : null;
            var written = DocumentSaver.Save(path, savePoint, open.Document.Format, existing, force: false);
            if (!written.IsSuccess)
            {
                return OperationResult<Unit>.Failure(written.Error);
            }

            open.DiskStamp = written.Value;
            open.Document.MarkSaved(savePoint);
            savedPoint = savePoint;
            return OperationResult.Success(Unit.Value);
        });
        if (!relocated.IsSuccess)
        {
            return OperationResult<OpenDocument>.Failure(relocated.Error);
        }

        // Relocate returns success only after the action succeeded, and the action assigns savedPoint on that path.
        Saved?.Invoke(open, savedPoint!);
        return OperationResult.Success(open);
    }

    /// <summary>
    /// Moves open documents to new workspace paths around a file-system <paramref name="action"/> (save-as, rename,
    /// move). New identities are reserved first, so a target that is already open fails (<c>already_exists</c>)
    /// before anything happens, and a concurrent <see cref="Open"/> of a new path waits for the outcome instead of
    /// loading a second live buffer. On success each <see cref="OpenDocument"/> (same live document, version and undo
    /// history) answers to its new path; if the action fails, nothing changes.
    /// </summary>
    internal OperationResult<Unit> Relocate(IReadOnlyList<(OpenDocument Open, WorkspacePath NewPath)> moves, Func<OperationResult<Unit>> action)
    {
        var reservations = new List<Reservation?>(moves.Count);
        foreach (var (open, newPath) in moves)
        {
            var newId = DocumentId.For(newPath, Root.Rules);
            if (newId == open.Id)
            {
                reservations.Add(null); // Same file under another spelling (case-only rename): only the display path changes.
                continue;
            }

            var reservation = new Reservation(newId);
            if (!_documents.TryAdd(newId, reservation.Entry))
            {
                Release(reservations);
                return OperationResult<Unit>.Failure(ErrorCodes.AlreadyExists, $"'{newPath}' is already open; close it first.");
            }

            reservations.Add(reservation);
        }

        var result = action();
        if (!result.IsSuccess)
        {
            Release(reservations);
            return result;
        }

        for (var i = 0; i < moves.Count; i++)
        {
            var (open, newPath) = moves[i];
            var oldId = open.Id;
            open.Id = DocumentId.For(newPath, Root.Rules);
            open.Location = Root.Resolve(newPath.Value).Value;
            if (reservations[i] is { } reservation)
            {
                reservation.Outcome.SetResult(open);
                _ = reservation.Entry.Value;
                _documents.TryRemove(oldId, out _);
            }
        }

        return OperationResult.Success(Unit.Value);
    }

    private void Release(List<Reservation?> reservations)
    {
        foreach (var reservation in reservations)
        {
            if (reservation is not null)
            {
                reservation.Outcome.SetResult(null);
                _documents.TryRemove(new KeyValuePair<DocumentId, Lazy<OperationResult<OpenDocument>>>(reservation.Id, reservation.Entry));
            }
        }
    }

    /// <summary>
    /// Re-reads the document's file and replaces its content as a new version (never an old version number).
    /// A dirty document is refused (<c>invalid_state</c>, reason <c>unsaved_changes</c>) unless
    /// <paramref name="discardChanges"/>. A missing or undecodable file leaves the document untouched.
    /// </summary>
    public OperationResult<DocumentChange> Reload(DocumentId id, bool discardChanges = false)
    {
        var open = Find(id);
        if (open is null)
        {
            return OperationResult<DocumentChange>.Failure(ErrorCodes.NotFound, $"'{id}' is not open.");
        }

        var path = open.Location.Absolute.Value;
        if (!File.Exists(path))
        {
            return OperationResult<DocumentChange>.Failure(ErrorCodes.NotFound, $"'{open.Id}' no longer exists on disk.");
        }

        var loaded = _load(path, _limits);
        if (!loaded.IsSuccess)
        {
            return OperationResult<DocumentChange>.Failure(loaded.Error);
        }

        var fresh = loaded.Value;
        var change = open.Document.Reload(fresh.Document.Snapshot.GetText(), fresh.Document.Format, discardChanges);
        if (change.IsSuccess)
        {
            open.DiskStamp = fresh.Stamp;
            open.Mode = fresh.Mode;
        }

        return change;
    }

    /// <summary>
    /// A registry slot held for a document about to arrive at <see cref="Id"/>. An <see cref="Open"/> that finds it
    /// waits for the outcome: the moved document, or (when released) a retry with a normal load.
    /// </summary>
    private sealed class Reservation
    {
        public Reservation(DocumentId id)
        {
            Id = id;
            Entry = new Lazy<OperationResult<OpenDocument>>(() => Outcome.Task.GetAwaiter().GetResult() is { } moved
                ? OperationResult.Success(moved)
                : OperationResult<OpenDocument>.Failure(ReservationReleased), LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public DocumentId Id { get; }

        public TaskCompletionSource<OpenDocument?> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Lazy<OperationResult<OpenDocument>> Entry { get; }
    }

    private static OperationResult<Unit> UnsavedChanges(OpenDocument open) =>
        OperationResult<Unit>.Failure(ErrorCodes.InvalidState, $"'{open.Id}' has unsaved changes.",
            new Dictionary<string, string> { ["reason"] = "unsaved_changes" });

    private OperationResult<OpenDocument> LoadEntry(DocumentId id, ResolvedPath location)
    {
        if (!location.Exists)
        {
            return OperationResult<OpenDocument>.Failure(ErrorCodes.NotFound, $"'{location.Relative}' does not exist.");
        }

        var loaded = _load(location.Absolute.Value, _limits);
        return loaded.IsSuccess
            ? OperationResult.Success(new OpenDocument(id, location, loaded.Value.Document, loaded.Value.Mode, loaded.Value.Stamp))
            : OperationResult<OpenDocument>.Failure(loaded.Error);
    }
}
