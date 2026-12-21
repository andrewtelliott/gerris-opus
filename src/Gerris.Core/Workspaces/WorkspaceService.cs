using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Search;

namespace Gerris.Core.Workspaces;

/// <summary>An open workspace: one root folder, its open documents, and the resources it owns until closed.</summary>
public sealed class Workspace
{
    private readonly List<IDisposable> _owned = [];
    private readonly Lock _gate = new();
    private readonly Lock _delivery = new();

    internal Workspace(WorkspaceRoot root, LoadLimits? limits, IgnoreRules exclusions)
    {
        Root = root;
        Exclusions = exclusions;
        Documents = new DocumentRegistry(root, limits);
        Files = new WorkspaceFiles(root, exclusions);
        Operations = new FileOperations(root, Documents);
        Search = new WorkspaceSearch(root, exclusions, Documents, limits);
    }

    public WorkspaceRoot Root { get; }

    /// <summary>What listing, search and pickers leave out (explicit opens are never filtered).</summary>
    public IgnoreRules Exclusions { get; }

    public DocumentRegistry Documents { get; }

    public WorkspaceFiles Files { get; }

    public FileOperations Operations { get; }

    public WorkspaceSearch Search { get; }

    /// <summary>
    /// External-change reconciliation for open documents; null when the workspace was opened without watching or
    /// watching could not be started (see <see cref="WatchError"/>).
    /// </summary>
    public ExternalChangeMonitor? ExternalChanges { get; internal set; }

    /// <summary>
    /// Why the tree is not being watched although watching was requested (e.g. the OS watch limit was reached);
    /// null otherwise. The workspace is fully usable, but external changes are not noticed: consumers should say so
    /// and re-list or reload on demand. Saves stay protected by the disk-stamp conflict check.
    /// </summary>
    public OperationError? WatchError { get; internal set; }

    public bool IsClosed { get; private set; }

    /// <summary>
    /// Raised on a watcher thread (never the UI thread) with each batch of external changes under the root, when the
    /// workspace was opened with watching. Never raised after the workspace is closed: closing waits for a batch that is already being delivered.
    /// </summary>
    public event Action<IReadOnlyList<FileChange>>? FilesChanged;

    /// <summary>Hands <paramref name="resource"/> (watcher, provider process, index) to the workspace; it is disposed when the workspace closes, newest first.</summary>
    public T Own<T>(T resource)
        where T : IDisposable
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(IsClosed, this);
            _owned.Add(resource);
            return resource;
        }
    }

    /// <summary>Types of the resources the workspace owns right now, oldest first: shows what opening and using it has activated.</summary>
    public IReadOnlyList<Type> OwnedResourceTypes
    {
        get
        {
            lock (_gate)
            {
                return [.. _owned.Select(resource => resource.GetType())];
            }
        }
    }

    /// <summary>Disposes every owned resource (newest first) even if some throw; returns the failures.</summary>
    internal IReadOnlyList<Exception> Release()
    {
        IDisposable[] owned;
        lock (_delivery)
        lock (_gate)
        {
            IsClosed = true;
            owned = [.. _owned];
            _owned.Clear();
        }

        var failures = new List<Exception>();
        for (var i = owned.Length - 1; i >= 0; i--)
        {
            try
            {
                owned[i].Dispose();
            }
#pragma warning disable CA1031 // One failing resource must not keep the others alive; failures are reported to the caller.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                failures.Add(exception);
            }
        }

        return failures;
    }

    internal void Deliver(IReadOnlyList<FileChange> batch)
    {
        lock (_delivery)
        {
            if (!IsClosed)
            {
                FilesChanged?.Invoke(batch);
            }
        }
    }
}

/// <summary>
/// Owns the (at most one) open workspace for an engine. Opening a different root while one is open is refused;
/// close it first. Closing applies one dirty-document policy to every open document before anything is released.
/// </summary>
public sealed class WorkspaceService(LoadLimits? limits = null)
{
    private readonly Lock _gate = new();

    public Workspace? Current { get; private set; }

    /// <summary>Raised after the open workspace changes (opened: the workspace; closed: null).</summary>
    public event Action<Workspace?>? CurrentChanged;

    /// <summary>Opens <paramref name="rootPath"/>; returns the current workspace if it is the same root.</summary>
    /// <param name="exclude">Exclusion patterns (<see cref="IgnoreRules"/>); null means <see cref="IgnoreRules.DefaultPatterns"/>.</param>
    /// <param name="watch">
    /// Watch the tree and reconcile open documents with external changes (owned by the workspace). If the OS watcher
    /// cannot be started, the workspace still opens, unwatched, and reports why in <see cref="Workspace.WatchError"/>.
    /// </param>
    public OperationResult<Workspace> Open(string rootPath, IReadOnlyList<string>? exclude = null, bool watch = true)
    {
        var root = WorkspaceRoot.Open(rootPath);
        if (!root.IsSuccess)
        {
            return OperationResult<Workspace>.Failure(root.Error);
        }

        Workspace opened;
        lock (_gate)
        {
            if (Current is { } current)
            {
                var rules = current.Root.Rules;
                return string.Equals(rules.Key(current.Root.Path), rules.Key(root.Value.Path), StringComparison.Ordinal)
                    ? OperationResult.Success(current)
                    : OperationResult<Workspace>.Failure(ErrorCodes.InvalidState,
                        $"Workspace '{current.Root.Path}' is open; close it before opening '{root.Value.Path}'.",
                        new Dictionary<string, string> { ["open"] = current.Root.Path.Value });
            }

            opened = new Workspace(root.Value, limits, IgnoreRules.Create(exclude ?? IgnoreRules.DefaultPatterns, root.Value.Rules));
            if (watch)
            {
                try
                {
                    // Owned newest-first: the monitor is released before the watcher it listens to.
                    var watcher = opened.Own(new WorkspaceWatcher(root.Value));
                    watcher.Changed += opened.Deliver;
                    opened.ExternalChanges = opened.Own(new ExternalChangeMonitor(opened.Documents, watcher));
                }
                catch (Exception exception) when (exception is IOException or ArgumentException or PlatformNotSupportedException)
                {
                    opened.WatchError = OperationError.FromException(exception);
                }
            }

            Current = opened;
        }

        CurrentChanged?.Invoke(opened);
        return OperationResult.Success(opened);
    }

    /// <summary>
    /// Closes the open workspace (a no-op when none is open). With <see cref="DirtyClosePolicy.Reject"/>, any dirty
    /// document refuses the whole close; with <see cref="DirtyClosePolicy.Save"/>, a failed save keeps everything open.
    /// Then all documents close and owned resources are disposed.
    /// </summary>
    public OperationResult<Unit> Close(DirtyClosePolicy whenDirty = DirtyClosePolicy.Reject)
    {
        Workspace closing;
        lock (_gate)
        {
            if (Current is null)
            {
                return OperationResult.Success(Unit.Value);
            }

            closing = Current;
            var dirty = closing.Documents.OpenDocuments.Where(d => d.Document.IsDirty).ToList();
            if (dirty.Count > 0 && whenDirty == DirtyClosePolicy.Reject)
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState,
                    $"{dirty.Count} document(s) have unsaved changes: {string.Join(", ", dirty.Select(d => d.Id))}.",
                    new Dictionary<string, string> { ["reason"] = "unsaved_changes", ["documents"] = string.Join('\n', dirty.Select(d => d.Id)) });
            }

            if (whenDirty == DirtyClosePolicy.Save)
            {
                foreach (var document in dirty)
                {
                    var saved = closing.Documents.Save(document.Id);
                    if (!saved.IsSuccess)
                    {
                        return OperationResult<Unit>.Failure(saved.Error);
                    }
                }
            }

            foreach (var document in closing.Documents.OpenDocuments)
            {
                closing.Documents.Close(document.Id, DirtyClosePolicy.Discard);
            }

            Current = null;
        }

        var failures = closing.Release();
        CurrentChanged?.Invoke(null);
        return failures.Count == 0
            ? OperationResult.Success(Unit.Value)
            : OperationResult<Unit>.Failure(ErrorCodes.Internal,
                $"The workspace closed, but {failures.Count} owned resource(s) failed to release: {string.Join("; ", failures.Select(f => f.GetType().Name + ": " + f.Message))}");
    }
}
