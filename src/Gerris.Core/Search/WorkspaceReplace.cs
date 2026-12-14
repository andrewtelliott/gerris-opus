using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;

namespace Gerris.Core.Search;

/// <summary>What happens to files after a workspace replacement is committed in memory.</summary>
public enum WorkspaceSavePolicy
{
    /// <summary>Documents keep the replaced text as unsaved changes, each undoable on its own.</summary>
    LeaveUnsaved,

    /// <summary>Each changed document is saved atomically (G-042); documents opened only for the replacement close once saved.</summary>
    SaveChanged,
}

/// <summary>One file's part of a staged replacement: the matches it replaces, its current text and the proposed text.</summary>
public sealed record FileReplacement(DocumentId Id, DocumentVersion BaseVersion, IReadOnlyList<ReplacementItem> Items, TextSnapshot Original, TextSnapshot Proposed);

/// <summary>Outcome of saving one changed document; <see cref="Error"/> is null when it was written.</summary>
public sealed record FileSaveOutcome(DocumentId Id, OperationError? Error)
{
    public bool Saved => Error is null;
}

/// <param name="Changes">One new version per changed document.</param>
/// <param name="Saves">Per-file save outcomes; empty under <see cref="WorkspaceSavePolicy.LeaveUnsaved"/>.</param>
public sealed record WorkspaceReplaceResult(IReadOnlyList<DocumentChange> Changes, IReadOnlyList<FileSaveOutcome> Saves);

/// <summary>
/// Replace across the workspace as a staged transaction. <see cref="Stage"/> finds every matching file (exclusions,
/// binary and oversized files skipped exactly as in workspace search), computes each file's replacements against the
/// document version it stages, and changes nothing. <see cref="Commit"/> applies every file in memory or none: a file
/// edited since staging rejects the whole commit (<c>stale_version</c>, <c>details.document</c>) and the stage is kept.
/// Saving is an explicit policy and happens per file; disk writes across files are not atomic, so each outcome is
/// reported and a document whose save failed stays open with its replaced text.
/// </summary>
public sealed class WorkspaceReplacement : IDisposable
{
    public const int DefaultMaxFiles = 1_000;
    public const int MaxReplacements = 100_000;
    private const int SearchPageSize = 100;

    private readonly DocumentRegistry _documents;
    private readonly EditTransaction _transaction;
    private readonly HashSet<DocumentId> _openedHere;
    private bool _finished;

    private WorkspaceReplacement(DocumentRegistry documents, EditTransaction transaction, IReadOnlyList<FileReplacement> files, HashSet<DocumentId> openedHere)
    {
        _documents = documents;
        _transaction = transaction;
        _openedHere = openedHere;
        Files = files;
    }

    /// <summary>Files that would change, in workspace search order.</summary>
    public IReadOnlyList<FileReplacement> Files { get; }

    public int TotalReplacements => Files.Sum(f => f.Items.Count);

    public static OperationResult<WorkspaceReplacement> Stage(Workspace workspace, SearchQuery query, string replacement, int maxFiles = DefaultMaxFiles, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(replacement);
        var pattern = SearchPattern.Create(query);
        if (!pattern.IsSuccess)
        {
            return OperationResult<WorkspaceReplacement>.Failure(pattern.Error);
        }

        if (maxFiles < 1)
        {
            return OperationResult<WorkspaceReplacement>.Failure(ErrorCodes.InvalidArgument, "The file limit must be positive.");
        }

        var documents = workspace.Documents;
        var transaction = new EditTransaction(documents);
        var openedHere = new HashSet<DocumentId>();
        var items = new List<IReadOnlyList<ReplacementItem>>();
        var total = 0;
        string? cursor = null;
        do
        {
            var page = workspace.Search.SearchPage(query, SearchPageSize, cursor, cancellationToken);
            if (!page.IsSuccess)
            {
                return Abandon(page.Error);
            }

            foreach (var hit in page.Value.Files)
            {
                if (items.Count == maxFiles)
                {
                    return Abandon(new OperationError(ErrorCodes.LimitExceeded, $"More than {maxFiles} files match; narrow the query or raise the limit.",
                        new Dictionary<string, string> { ["maxFiles"] = maxFiles.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
                }

                var id = DocumentId.For(hit.Path, workspace.Root.Rules);
                var wasOpen = documents.Find(id) is not null;
                var opened = documents.Open(hit.Path.Value);
                if (!opened.IsSuccess)
                {
                    return Abandon(opened.Error);
                }

                if (!wasOpen)
                {
                    openedHere.Add(opened.Value.Id);
                }

                using var lease = opened.Value.Document.CaptureSnapshot();
                var preview = pattern.Value.PreviewReplace(lease.Text, replacement, Math.Max(1, MaxReplacements - total), cancellationToken);
                if (!preview.IsSuccess)
                {
                    return Abandon(preview.Error);
                }

                if (preview.Value.Truncated || total + preview.Value.Items.Count > MaxReplacements)
                {
                    return Abandon(new OperationError(ErrorCodes.LimitExceeded, $"More than {MaxReplacements} replacements; narrow the query."));
                }

                if (preview.Value.Items.Count == 0)
                {
                    // The file changed since the search found it; nothing to replace there now.
                    if (!wasOpen && openedHere.Remove(opened.Value.Id))
                    {
                        documents.Close(opened.Value.Id, DirtyClosePolicy.Reject);
                    }

                    continue;
                }

                var staged = transaction.Stage(hit.Path.Value, lease.Version, preview.Value.ToEdits());
                if (!staged.IsSuccess)
                {
                    return Abandon(staged.Error);
                }

                items.Add(preview.Value.Items);
                total += preview.Value.Items.Count;
            }

            cursor = page.Value.NextCursor;
        }
        while (cursor is not null);

        var files = transaction.Preview().Select((p, i) => new FileReplacement(p.Id, p.BaseVersion, items[i], p.Original, p.Proposed)).ToList();
        return OperationResult.Success(new WorkspaceReplacement(documents, transaction, files, openedHere));

        OperationResult<WorkspaceReplacement> Abandon(OperationError error)
        {
            transaction.Rollback();
            CloseAll(documents, openedHere);
            return OperationResult<WorkspaceReplacement>.Failure(error);
        }
    }

    /// <summary>
    /// Applies every staged file as one new version (and one undo step) each, or none of them, then follows
    /// <paramref name="policy"/>. A failed commit keeps the stage: inspect <see cref="Files"/>, then <see cref="Rollback"/>.
    /// </summary>
    public OperationResult<WorkspaceReplaceResult> Commit(WorkspaceSavePolicy policy)
    {
        if (_finished)
        {
            return OperationResult<WorkspaceReplaceResult>.Failure(ErrorCodes.InvalidState, "The replacement was already committed or rolled back.");
        }

        var committed = _transaction.Commit();
        if (!committed.IsSuccess)
        {
            return OperationResult<WorkspaceReplaceResult>.Failure(committed.Error);
        }

        _finished = true;
        var saves = new List<FileSaveOutcome>();
        if (policy == WorkspaceSavePolicy.SaveChanged)
        {
            foreach (var file in Files)
            {
                var saved = _documents.Save(file.Id);
                saves.Add(new FileSaveOutcome(file.Id, saved.IsSuccess ? null : saved.Error));
                if (saved.IsSuccess && _openedHere.Contains(file.Id))
                {
                    _documents.Close(file.Id, DirtyClosePolicy.Reject);
                }
            }
        }

        return OperationResult.Success(new WorkspaceReplaceResult(committed.Value, saves));
    }

    /// <summary>Discards the stage; documents opened only for the replacement are closed again.</summary>
    public void Rollback()
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        _transaction.Rollback();
        CloseAll(_documents, _openedHere);
    }

    public void Dispose() => Rollback();

    /// <summary>Closes documents opened for staging; one edited meanwhile stays open (Reject keeps unsaved text).</summary>
    private static void CloseAll(DocumentRegistry documents, HashSet<DocumentId> openedHere)
    {
        foreach (var id in openedHere)
        {
            documents.Close(id, DirtyClosePolicy.Reject);
        }
    }
}
