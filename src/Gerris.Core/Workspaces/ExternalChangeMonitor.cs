using Gerris.Core.Documents;
using Gerris.Core.Results;

namespace Gerris.Core.Workspaces;

public enum ExternalChangeKind
{
    /// <summary>A clean document was reloaded with the new disk content.</summary>
    Reloaded,

    /// <summary>The file changed on disk while the document has unsaved edits (or could not be reloaded); nothing was touched.</summary>
    Conflict,

    /// <summary>The document's file no longer exists; the document stays open with its text.</summary>
    DeletedOnDisk,
}

public sealed record ExternalChange(DocumentId Id, ExternalChangeKind Kind, string? Detail = null);

/// <summary>
/// Reconciles open documents with changes made by other programs. The file's disk stamp, not the watcher event kind,
/// decides: an unchanged stamp (e.g. our own atomic save) is ignored; a clean document reloads; a dirty one raises a
/// <see cref="ExternalChangeKind.Conflict"/> and keeps its unsaved text and old stamp, so a later save still refuses
/// to overwrite (G-042). A missing file raises <see cref="ExternalChangeKind.DeletedOnDisk"/> and closes nothing.
/// The same disk state is reported once.
/// </summary>
public sealed class ExternalChangeMonitor : IDisposable
{
    private readonly WorkspaceWatcher? _watcher;
    private readonly DocumentRegistry _documents;
    private readonly Dictionary<DocumentId, FileStamp?> _reported = [];
    private readonly Lock _gate = new();

    /// <param name="watcher">Source of change batches; null when batches are fed through <see cref="Handle"/> directly.</param>
    public ExternalChangeMonitor(DocumentRegistry documents, WorkspaceWatcher? watcher)
    {
        _documents = documents;
        _watcher = watcher;
        if (watcher is not null)
        {
            watcher.Changed += Handle;
        }
    }

    public event Action<ExternalChange>? Changed;

    /// <summary>Checks every open document at or below a changed path (all of them on a rescan).</summary>
    public void Handle(IReadOnlyList<FileChange> batch)
    {
        var rescan = batch.Any(c => c.Kind == FileChangeKind.Rescan);
        var rules = _documents.Root.Rules;
        foreach (var document in _documents.OpenDocuments)
        {
            if (rescan || batch.Any(c => document.Id.Path.IsWithin(c.Path, rules) || (c.OldPath is { } old && document.Id.Path.IsWithin(old, rules))))
            {
                Check(document);
            }
        }
    }

    public void Dispose()
    {
        if (_watcher is not null)
        {
            _watcher.Changed -= Handle;
        }
    }

    private void Check(OpenDocument document)
    {
        var file = new FileInfo(document.Location.Absolute.Value);
        if (!file.Exists)
        {
            Report(document, null, ExternalChangeKind.DeletedOnDisk, null);
            return;
        }

        var stamp = FileStamp.Of(file);
        if (stamp == document.DiskStamp)
        {
            Forget(document);
            return;
        }

        if (document.Document.IsDirty)
        {
            Report(document, stamp, ExternalChangeKind.Conflict, "unsaved_changes");
            return;
        }

        // Reload refuses atomically if the document became dirty meanwhile: that is a conflict, not data loss.
        var reloaded = _documents.Reload(document.Id);
        if (reloaded.IsSuccess)
        {
            Forget(document);
            Changed?.Invoke(new ExternalChange(document.Id, ExternalChangeKind.Reloaded));
        }
        else
        {
            Report(document, stamp, ExternalChangeKind.Conflict, reloaded.Error.Details?.GetValueOrDefault("reason") ?? reloaded.Error.Code);
        }
    }

    private void Report(OpenDocument document, FileStamp? stamp, ExternalChangeKind kind, string? detail)
    {
        lock (_gate)
        {
            if (_reported.TryGetValue(document.Id, out var previous) && previous == stamp)
            {
                return;
            }

            _reported[document.Id] = stamp;
        }

        Changed?.Invoke(new ExternalChange(document.Id, kind, detail));
    }

    private void Forget(OpenDocument document)
    {
        lock (_gate)
        {
            _reported.Remove(document.Id);
        }
    }
}
