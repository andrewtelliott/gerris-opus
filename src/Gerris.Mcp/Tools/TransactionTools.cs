using System.Text.Json.Serialization;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Transaction tool rows (G-277): stage edits to several documents, preview the combined result, then commit all or
/// none. Commit is the shared all-or-nothing <see cref="EditTransaction"/>; a version conflict rejects every document.
/// </summary>
internal static class TransactionTools
{
    /// <summary>Most documents one transaction may stage; bounds the response size.</summary>
    internal const int MaxDocuments = 32;

    /// <summary>
    /// Largest proposed text included in a whole-transaction preview. Bigger documents are summarized, and their edits
    /// are read page by page with <c>preview_transaction</c> and a path.
    /// </summary>
    internal const int MaxProposedChars = 16 * 1024;

    private const string BeginSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "changes":{"type":"array","minItems":1,"maxItems":32,"description":"Documents to edit. Each document may appear once; './a.txt' and 'a.txt' are the same document.","items":{
            "type":"object","properties":{
              "path":{"type":"string","description":"Document path, relative to the workspace root."},
              "expectedVersion":{"type":"integer","minimum":1,"description":"Version the edits were made against."},
              "edits":{"type":"array","maxItems":1000,"items":{
                "type":"object","properties":{
                  "offset":{"type":"integer","minimum":0,"description":"UTF-16 offset where the replaced range starts."},
                  "length":{"type":"integer","minimum":0,"description":"UTF-16 length of the replaced range; 0 inserts."},
                  "text":{"type":"string","description":"Replacement text."}
                },"required":["offset","length","text"],"additionalProperties":false}}
            },"required":["path","expectedVersion","edits"],"additionalProperties":false}}
        },"required":["workspaceId","changes"],"additionalProperties":false}
        """;

    private const string TransactionIdSchema = """
        {"type":"object","properties":{
          "transactionId":{"type":"string","description":"Id returned by begin_transaction."}
        },"required":["transactionId"],"additionalProperties":false}
        """;

    private const string PreviewSchema = """
        {"type":"object","properties":{
          "transactionId":{"type":"string","description":"Id returned by begin_transaction."},
          "path":{"type":"string","description":"A document in the transaction, to page through its edits. Omit for the summary of every document."},
          "cursor":{"type":"string","description":"With path: nextCursor of the previous page; omit for the first page."}
        },"required":["transactionId"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("begin_transaction", BeginSchema, McpToolAdapters.Sync(BeginTransaction), TransactionJsonContext.Default.TransactionStarted),
        new("preview_transaction", PreviewSchema, McpToolAdapters.Sync(PreviewTransaction), TransactionJsonContext.Default.TransactionPreview),
        new("commit_transaction", TransactionIdSchema, McpToolAdapters.Sync(CommitTransaction), TransactionJsonContext.Default.TransactionCommitted),
        new("rollback_transaction", TransactionIdSchema, McpToolAdapters.Sync(RollbackTransaction), TransactionJsonContext.Default.TransactionState),
        new("get_transaction_status", TransactionIdSchema, McpToolAdapters.Sync(GetTransactionStatus), TransactionJsonContext.Default.TransactionStatus),
    ];

    private static CallToolResult BeginTransaction(McpToolCall call) =>
        call.WithWorkspace(TransactionJsonContext.Default.BeginTransactionArgs,
            (args, workspace) => BeginIn(call.Session, args, workspace));

    private static CallToolResult BeginIn(McpSession session, BeginTransactionArgs args, Workspace workspace)
    {
        if (args.Changes is null || args.Changes.Count is < 1 or > MaxDocuments)
        {
            return SearchTools.Invalid($"changes must list between 1 and {MaxDocuments} documents.");
        }

        var staged = Stage(args.Changes, workspace);
        if (!staged.IsSuccess)
        {
            return McpResults.Failure(staged.Error);
        }

        var added = session.Transactions.Add(staged.Value.Transaction, workspace, staged.Value.Paths);
        if (!added.IsSuccess)
        {
            // The caller still owns the stage when the session refuses it; dispose it so its documents close again.
            staged.Value.Transaction.Dispose();
            return McpResults.Failure(added.Error);
        }

        return McpResults.Success(
            new TransactionStarted(added.Value, staged.Value.Paths),
            TransactionJsonContext.Default.TransactionStarted);
    }

    private static CallToolResult PreviewTransaction(McpToolCall call)
    {
        var bound = call.Bind(TransactionJsonContext.Default.TransactionPreviewArgs);
        if (!bound.IsSuccess)
        {
            return McpResults.Failure(bound.Error);
        }

        var args = bound.Value;
        if (args.TransactionId is null)
        {
            return SearchTools.Invalid("transactionId is required.");
        }

        var found = call.Session.Transactions.Find(args.TransactionId);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        return args.Path is null
            ? PreviewIn(args.TransactionId, found.Value)
            : EditsIn(args.TransactionId, found.Value, args.Path, args.Cursor);
    }

    private static CallToolResult CommitTransaction(McpToolCall call) =>
        WithTransaction(call, (id, open) => CommitIn(call.Session, id, open));

    private static CallToolResult RollbackTransaction(McpToolCall call)
    {
        var id = BindId(call);
        if (!id.IsSuccess)
        {
            return McpResults.Failure(id.Error);
        }

        // Rollback needs no open workspace, so it releases even a stale transaction.
        return call.Session.Transactions.Release(id.Value)
            ? McpResults.Success(new TransactionState(id.Value, "rolled_back"), TransactionJsonContext.Default.TransactionState)
            : McpResults.Failure(new OperationError(ErrorCodes.NotFound, "Transaction id is not known to this session."));
    }

    private static CallToolResult GetTransactionStatus(McpToolCall call) =>
        WithTransaction(call, (id, open) => McpResults.Success(
            new TransactionStatus(id, "staged", open.Paths, call.Session.Transactions.Count),
            TransactionJsonContext.Default.TransactionStatus));

    /// <summary>Binds the transaction id and resolves it in this session; <c>not_found</c> or stale-workspace errors pass through.</summary>
    private static CallToolResult WithTransaction(McpToolCall call, Func<string, OpenTransaction, CallToolResult> body)
    {
        var id = BindId(call);
        if (!id.IsSuccess)
        {
            return McpResults.Failure(id.Error);
        }

        var found = call.Session.Transactions.Find(id.Value);
        return found.IsSuccess
            ? body(id.Value, found.Value)
            : McpResults.Failure(found.Error);
    }

    /// <summary>Binds <c>transactionId</c>; a missing id is <c>invalid_argument</c>, not a dictionary failure.</summary>
    private static OperationResult<string> BindId(McpToolCall call)
    {
        var bound = call.Bind(TransactionJsonContext.Default.TransactionIdArgs);
        if (!bound.IsSuccess)
        {
            return bound.Error;
        }

        return bound.Value.TransactionId is null
            ? OperationResult<string>.Failure(ErrorCodes.InvalidArgument, "transactionId is required.")
            : OperationResult<string>.Success(bound.Value.TransactionId);
    }

    /// <summary>
    /// Summarizes every document. A document's proposed text is included when it is small and the whole list still fits
    /// one response (<c>proposedIncluded</c> says which); otherwise its edits are paged with a path.
    /// </summary>
    private static CallToolResult PreviewIn(string id, OpenTransaction open)
    {
        var previews = open.Transaction.Preview();
        var documents = new List<DocumentEditPreview>(previews.Count);
        var used = 0;
        for (var i = 0; i < previews.Count; i++)
        {
            var preview = previews[i];
            var summary = new DocumentEditPreview(open.Paths[i], preview.BaseVersion.Value, preview.Edits.Count, false, null);
            var item = summary;
            if (preview.Proposed.Length <= MaxProposedChars)
            {
                var withText = summary with { ProposedIncluded = true, Proposed = preview.Proposed.GetText() };
                if (used + ResponseBudget.Bytes(withText, TransactionJsonContext.Default.DocumentEditPreview) <= ResponseBudget.ListBytes)
                {
                    item = withText;
                }
            }

            used += ResponseBudget.Bytes(item, TransactionJsonContext.Default.DocumentEditPreview);
            if (used > ResponseBudget.ListBytes)
            {
                return McpResults.Failure(new OperationError(
                    ErrorCodes.LimitExceeded,
                    "The transaction's document list does not fit one response; commit it, or roll it back and stage fewer documents."));
            }

            documents.Add(item);
        }

        return McpResults.Success(
            new TransactionPreview(id, documents),
            TransactionJsonContext.Default.TransactionPreview);
    }

    /// <summary>One document's edits, one page at a time. The cursor is bound to the document's base version.</summary>
    private static CallToolResult EditsIn(string id, OpenTransaction open, string path, string? cursor)
    {
        var opened = open.Workspace.Documents.Open(path);
        if (!opened.IsSuccess)
        {
            return McpResults.Failure(opened.Error);
        }

        var canonical = opened.Value.Id.Path.Value;
        var index = -1;
        for (var i = 0; i < open.Paths.Count; i++)
        {
            if (open.Paths[i] == canonical)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return McpResults.Failure(new OperationError(
                ErrorCodes.NotFound,
                "That document is not part of this transaction.",
                new Dictionary<string, string> { ["path"] = canonical }));
        }

        var preview = open.Transaction.Preview()[index];
        var version = preview.BaseVersion.Value;
        var edits = preview.Edits
            .Select(e => new TextEditResult(e.Range.Start, e.Range.End, e.NewText))
            .ToList();
        var page = McpPaging.Items(
            edits,
            version.ToString(System.Globalization.CultureInfo.InvariantCulture),
            cursor,
            TransactionJsonContext.Default.TextEditResult);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new TransactionDocumentEdits(id, canonical, version, page.Value.Items, page.Value.NextCursor),
            TransactionJsonContext.Default.TransactionDocumentEdits);
    }

    private static CallToolResult CommitIn(McpSession session, string id, OpenTransaction open)
    {
        var committed = open.Transaction.Commit();
        if (!committed.IsSuccess)
        {
            // The stage is kept, so the caller can roll back or fix the conflict and commit again.
            return McpResults.Failure(committed.Error);
        }

        session.Transactions.Release(id);
        var changed = committed.Value
            .Select((change, i) => new ChangedDocument(open.Paths[i], change.NewVersion.Value))
            .ToList();
        return McpResults.Success(
            new TransactionCommitted(id, changed),
            TransactionJsonContext.Default.TransactionCommitted);
    }

    /// <summary>
    /// Stages every change into one transaction and returns the canonical document paths. Each change is staged before
    /// its path is canonicalized, because <see cref="EditTransaction"/> closes only the documents it opened itself. A
    /// failure disposes the transaction, so no partial stage is kept.
    /// </summary>
    private static OperationResult<StagedChanges> Stage(IReadOnlyList<TransactionChange> changes, Workspace workspace)
    {
        var transaction = new EditTransaction(workspace.Documents);
        var paths = new List<string>(changes.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            var failure = Validate(change);
            if (failure is null)
            {
                var canonical = StageOne(transaction, workspace, change);
                if (!canonical.IsSuccess)
                {
                    failure = canonical.Error;
                }
                else if (!seen.Add(canonical.Value))
                {
                    failure = new OperationError(
                        ErrorCodes.InvalidArgument,
                        $"'{change.Path}' names a document that is already in this transaction.");
                }
                else
                {
                    paths.Add(canonical.Value);
                }
            }

            if (failure is not null)
            {
                transaction.Dispose();
                return failure;
            }
        }

        return OperationResult<StagedChanges>.Success(new StagedChanges(transaction, paths));
    }

    private static OperationResult<string> StageOne(EditTransaction transaction, Workspace workspace, TransactionChange change)
    {
        var edits = new List<TextEdit>(change.Edits.Count);
        foreach (var edit in change.Edits)
        {
            edits.Add(TextEdit.Replace(edit.Offset, edit.Length, edit.Text));
        }

        var staged = transaction.Stage(change.Path, DocumentVersion.FromValue(change.ExpectedVersion), edits);
        if (!staged.IsSuccess)
        {
            return staged.Error;
        }

        // The document is open now (staged), so this only reads its canonical id.
        var opened = workspace.Documents.Open(change.Path);
        return opened.IsSuccess
            ? OperationResult<string>.Success(opened.Value.Id.Path.Value)
            : opened.Error;
    }

    private static OperationError? Validate(TransactionChange? change)
    {
        if (change is null || change.Path is null || change.Edits is null)
        {
            return new OperationError(ErrorCodes.InvalidArgument, "Each change needs a path and an edits list.");
        }

        if (change.ExpectedVersion < 1)
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"expectedVersion for '{change.Path}' must be at least 1.");
        }

        if (change.Edits.Count > DocumentTools.MaxEdits)
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"'{change.Path}' has more than {DocumentTools.MaxEdits} edits.");
        }

        foreach (var edit in change.Edits)
        {
            if (edit is null || edit.Text is null)
            {
                return new OperationError(ErrorCodes.InvalidArgument, $"An edit to '{change.Path}' is missing its text.");
            }

            if (edit.Offset < 0 || edit.Length < 0)
            {
                return new OperationError(ErrorCodes.InvalidArgument, $"An edit to '{change.Path}' has a negative offset or length.");
            }
        }

        return null;
    }

    /// <summary>A staged transaction and its documents' canonical paths, in the order given.</summary>
    private sealed record StagedChanges(EditTransaction Transaction, IReadOnlyList<string> Paths);
}

/// <summary>Documents one transaction edits; each carries the version its edits were made against.</summary>
internal sealed class BeginTransactionArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required IReadOnlyList<TransactionChange> Changes { get; init; }
}

/// <summary>One document's edits within a transaction.</summary>
internal sealed record TransactionChange(string Path, long ExpectedVersion, IReadOnlyList<TransactionEdit> Edits);

/// <summary>Replace the range at <see cref="Offset"/>, <see cref="Length"/> UTF-16 units long, with <see cref="Text"/>.</summary>
internal sealed record TransactionEdit(int Offset, int Length, string Text);

internal sealed class TransactionIdArgs
{
    public required string TransactionId { get; init; }
}

internal sealed class TransactionPreviewArgs
{
    public required string TransactionId { get; init; }

    public string? Path { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Result of <c>begin_transaction</c>: the id to preview, commit or roll back, and the canonical paths staged.</summary>
internal sealed record TransactionStarted(string TransactionId, IReadOnlyList<string> Documents);

/// <summary>One edit in a preview; offsets are UTF-16 in the document as it was staged.</summary>
internal sealed record TextEditResult(int Start, int End, string NewText);

/// <summary>
/// One document's preview. <see cref="Proposed"/> is set only when <see cref="ProposedIncluded"/> is true; otherwise read
/// the edits with <c>preview_transaction</c> and the path.
/// </summary>
internal sealed record DocumentEditPreview(string Path, long BaseVersion, int EditCount, bool ProposedIncluded, string? Proposed);

/// <summary>Result of <c>preview_transaction</c> without a path: a summary of every document, nothing written yet.</summary>
internal sealed record TransactionPreview(string TransactionId, IReadOnlyList<DocumentEditPreview> Documents);

/// <summary>Result of <c>preview_transaction</c> with a path: one page of that document's edits.</summary>
internal sealed record TransactionDocumentEdits(string TransactionId, string Path, long BaseVersion, IReadOnlyList<TextEditResult> Edits, string? NextCursor);

/// <summary>Result of <c>commit_transaction</c>: each document with its new version.</summary>
internal sealed record TransactionCommitted(string TransactionId, IReadOnlyList<ChangedDocument> Documents);

/// <summary>Result of <c>rollback_transaction</c>.</summary>
internal sealed record TransactionState(string TransactionId, string State);

/// <summary>Result of <c>get_transaction_status</c>.</summary>
internal sealed record TransactionStatus(string TransactionId, string State, IReadOnlyList<string> Documents, int OpenTransactions);

/// <summary>The transaction tools' JSON contract (NativeAOT-safe, same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(BeginTransactionArgs))]
[JsonSerializable(typeof(TransactionIdArgs))]
[JsonSerializable(typeof(TransactionPreviewArgs))]
[JsonSerializable(typeof(TransactionStarted))]
[JsonSerializable(typeof(DocumentEditPreview))]
[JsonSerializable(typeof(TransactionPreview))]
[JsonSerializable(typeof(TextEditResult))]
[JsonSerializable(typeof(TransactionDocumentEdits))]
[JsonSerializable(typeof(TransactionCommitted))]
[JsonSerializable(typeof(TransactionState))]
[JsonSerializable(typeof(TransactionStatus))]
[JsonSerializable(typeof(ChangedDocument))]
internal sealed partial class TransactionJsonContext : JsonSerializerContext;
