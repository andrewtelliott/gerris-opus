using System.Collections.Concurrent;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Core.Documents;

/// <summary>An open document in the workspace: identity, canonical location, live content and disk state.</summary>
public sealed class OpenDocument(DocumentId id, ResolvedPath location, Document document, LoadMode mode, FileStamp diskStamp)
{
    public DocumentId Id { get; } = id;

    public ResolvedPath Location { get; } = location;

    public Document Document { get; } = document;

    public LoadMode Mode { get; } = mode;

    /// <summary>Disk state when last loaded or saved (conflict detection, G-042).</summary>
    public FileStamp DiskStamp { get; internal set; } = diskStamp;
}

/// <summary>
/// The workspace's single set of open documents. Every spelling of a file (relative, absolute, different case on a
/// case-insensitive volume, through an internal link) resolves to one canonical <see cref="DocumentId"/>, and
/// opening an already-open document returns the same live buffer and version without reading the disk again,
/// even when UI and MCP open it concurrently.
/// </summary>
public sealed class DocumentRegistry
{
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
        var entry = _documents.GetOrAdd(id, key => new Lazy<OperationResult<OpenDocument>>(
            () => LoadEntry(key, resolved.Value), LazyThreadSafetyMode.ExecutionAndPublication));
        var result = entry.Value;
        if (!result.IsSuccess)
        {
            // Failed loads are not cached: a later open retries (the file may have been fixed or created).
            _documents.TryRemove(new KeyValuePair<DocumentId, Lazy<OperationResult<OpenDocument>>>(id, entry));
        }

        return result;
    }

    public OpenDocument? Find(DocumentId id) =>
        _documents.TryGetValue(id, out var entry) && entry.IsValueCreated && entry.Value.IsSuccess ? entry.Value.Value : null;

    public OpenDocument? Find(string path)
    {
        var resolved = Root.Resolve(path);
        return resolved.IsSuccess ? Find(DocumentId.For(resolved.Value.Relative, Root.Rules)) : null;
    }

    /// <summary>Forgets an open document (dirty-state policy is enforced by callers, G-044).</summary>
    public bool Remove(DocumentId id) => _documents.TryRemove(id, out _);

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
