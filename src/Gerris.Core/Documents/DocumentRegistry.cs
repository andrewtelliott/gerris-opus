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

    public IReadOnlyList<OpenDocument> OpenDocuments =>
        [.. _documents.Values.Where(l => l.IsValueCreated && l.Value.IsSuccess).Select(l => l.Value.Value).OrderBy(d => d.Id.Path)];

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
            var entry = _documents.GetOrAdd(id, key => new Lazy<OperationResult<OpenDocument>>(
                () => LoadEntry(key, resolved.Value), LazyThreadSafetyMode.ExecutionAndPublication));
            var result = entry.Value;
            if (result.IsSuccess)
            {
                return result;
            }

            // Failed loads are not cached: a later open retries (the file may have been fixed or created).
            _documents.TryRemove(new KeyValuePair<DocumentId, Lazy<OperationResult<OpenDocument>>>(id, entry));
            if (!ReferenceEquals(result.Error, ReservationReleased))
            {
                return result;
            }
        }
    }

    public OpenDocument? Find(DocumentId id) =>
        _documents.TryGetValue(id, out var entry) && entry.IsValueCreated && entry.Value.IsSuccess ? entry.Value.Value : null;

    public OpenDocument? Find(string path)
    {
        var resolved = Root.Resolve(path);
        return resolved.IsSuccess ? Find(DocumentId.For(resolved.Value.Relative, Root.Rules)) : null;
    }

    /// <summary>
    /// Closes a document. A clean document always closes. A dirty one follows <paramref name="whenDirty"/>:
    /// <see cref="DirtyClosePolicy.Reject"/> refuses (<c>invalid_state</c>, reason <c>unsaved_changes</c>),
    /// <see cref="DirtyClosePolicy.Discard"/> drops the changes, <see cref="DirtyClosePolicy.Save"/> saves first and
    /// stays open if the save fails (or the document was edited while saving).
    /// </summary>
    public OperationResult<Unit> Close(DocumentId id, DirtyClosePolicy whenDirty = DirtyClosePolicy.Reject)
    {
        var open = Find(id);
        if (open is null)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.NotFound, $"'{id}' is not open.");
        }

        if (open.Document.IsDirty)
        {
            switch (whenDirty)
            {
                case DirtyClosePolicy.Reject:
                    return UnsavedChanges(open);
                case DirtyClosePolicy.Save:
                    var saved = Save(id);
                    if (!saved.IsSuccess)
                    {
                        return OperationResult<Unit>.Failure(saved.Error);
                    }

                    if (open.Document.IsDirty)
                    {
                        return UnsavedChanges(open);
                    }

                    break;
                case DirtyClosePolicy.Discard:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(whenDirty), whenDirty, null);
            }
        }

        _documents.TryRemove(id, out _);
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

        var savePoint = open.Document.CaptureSavePoint();
        var saved = DocumentSaver.Save(open.Location.Absolute.Value, savePoint, open.Document.Format, open.DiskStamp, force);
        if (saved.IsSuccess)
        {
            open.DiskStamp = saved.Value;
            open.Document.MarkSaved(savePoint);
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

        var newId = DocumentId.For(target.Value.Relative, Root.Rules);
        if (newId == id)
        {
            var saved = Save(id);
            return saved.IsSuccess ? OperationResult.Success(open) : OperationResult<OpenDocument>.Failure(saved.Error);
        }

        // Reserve the target identity for the duration of the write, so a concurrent Open of the target waits for the
        // outcome instead of loading a second live buffer. If the save fails, the reservation is released and such an
        // Open retries with a normal load.
        var outcome = new TaskCompletionSource<OpenDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reservation = new Lazy<OperationResult<OpenDocument>>(() => outcome.Task.GetAwaiter().GetResult() is { } moved
            ? OperationResult.Success(moved)
            : OperationResult<OpenDocument>.Failure(ReservationReleased), LazyThreadSafetyMode.ExecutionAndPublication);
        if (!_documents.TryAdd(newId, reservation))
        {
            return OperationResult<OpenDocument>.Failure(ErrorCodes.AlreadyExists, $"'{target.Value.Relative}' is already open; close it before saving over it.");
        }

        var path = target.Value.Absolute.Value;
        var savePoint = open.Document.CaptureSavePoint();
        FileStamp? existing = overwrite && File.Exists(path) ? FileStamp.Of(new FileInfo(path)) : null;
        var written = DocumentSaver.Save(path, savePoint, open.Document.Format, existing, force: false);
        if (!written.IsSuccess)
        {
            outcome.SetResult(null);
            _documents.TryRemove(new KeyValuePair<DocumentId, Lazy<OperationResult<OpenDocument>>>(newId, reservation));
            return OperationResult<OpenDocument>.Failure(written.Error);
        }

        open.Id = newId;
        open.Location = Root.Resolve(newPath).Value;
        open.DiskStamp = written.Value;
        open.Document.MarkSaved(savePoint);
        outcome.SetResult(open);
        _ = reservation.Value;
        _documents.TryRemove(id, out _);
        return OperationResult.Success(open);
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
