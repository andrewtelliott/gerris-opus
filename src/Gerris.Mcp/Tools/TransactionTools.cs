using System.Globalization;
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

    /// <summary>Most proposed characters one preview returns; a larger transaction is previewed by commit alone.</summary>
    internal const int MaxPreviewChars = 32 * 1024;

    private const string BeginSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "changes":{"type":"array","minItems":1,"maxItems":32,"description":"Documents to edit. Each path may appear once.","items":{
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

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("begin_transaction", BeginSchema, McpToolAdapters.Sync(BeginTransaction)),
        new("preview_transaction", TransactionIdSchema, McpToolAdapters.Sync(PreviewTransaction)),
        new("commit_transaction", TransactionIdSchema, McpToolAdapters.Sync(CommitTransaction)),
        new("rollback_transaction", TransactionIdSchema, McpToolAdapters.Sync(RollbackTransaction)),
        new("get_transaction_status", TransactionIdSchema, McpToolAdapters.Sync(GetTransactionStatus)),
    ];

    private static CallToolResult BeginTransaction(McpToolCall call) =>
        call.WithWorkspace(TransactionJsonContext.Default.BeginTransactionArgs,
            (args, workspace) => BeginIn(call.Session, args, workspace));

    private static CallToolResult BeginIn(McpSession session, BeginTransactionArgs args, Workspace workspace)
    {
        if (args.Changes.Count is < 1 or > MaxDocuments)
        {
            return SearchTools.Invalid($"changes must list between 1 and {MaxDocuments} documents.");
        }

        var staged = Stage(args.Changes, workspace);
        if (!staged.IsSuccess)
        {
            return McpResults.Failure(staged.Error);
        }

        var paths = args.Changes.Select(c => c.Path).ToList();
        var added = session.Transactions.Add(staged.Value, workspace, paths);
        return added.IsSuccess
            ? McpResults.Success(new TransactionStarted(added.Value, paths), TransactionJsonContext.Default.TransactionStarted)
            : McpResults.Failure(added.Error);
    }

    private static CallToolResult PreviewTransaction(McpToolCall call) =>
        WithTransaction(call, PreviewIn);

    private static CallToolResult CommitTransaction(McpToolCall call) =>
        WithTransaction(call, (id, open) => CommitIn(call.Session, id, open));

    private static CallToolResult RollbackTransaction(McpToolCall call)
    {
        var bound = call.Bind(TransactionJsonContext.Default.TransactionIdArgs);
        if (!bound.IsSuccess)
        {
            return McpResults.Failure(bound.Error);
        }

        // Rollback needs no open workspace, so it releases even a stale transaction.
        return call.Session.Transactions.Release(bound.Value.TransactionId)
            ? McpResults.Success(new TransactionState(bound.Value.TransactionId, "rolled_back"), TransactionJsonContext.Default.TransactionState)
            : McpResults.Failure(new OperationError(ErrorCodes.NotFound, "Transaction id is not known to this session."));
    }

    private static CallToolResult GetTransactionStatus(McpToolCall call) =>
        WithTransaction(call, (id, open) => McpResults.Success(
            new TransactionStatus(id, "staged", open.Paths, call.Session.Transactions.Count),
            TransactionJsonContext.Default.TransactionStatus));

    /// <summary>Binds the transaction id and resolves it in this session; <c>not_found</c> or stale-workspace errors pass through.</summary>
    private static CallToolResult WithTransaction(McpToolCall call, Func<string, OpenTransaction, CallToolResult> body)
    {
        var bound = call.Bind(TransactionJsonContext.Default.TransactionIdArgs);
        if (!bound.IsSuccess)
        {
            return McpResults.Failure(bound.Error);
        }

        var found = call.Session.Transactions.Find(bound.Value.TransactionId);
        return found.IsSuccess
            ? body(bound.Value.TransactionId, found.Value)
            : McpResults.Failure(found.Error);
    }

    private static CallToolResult PreviewIn(string id, OpenTransaction open)
    {
        var previews = open.Transaction.Preview();
        var documents = new List<DocumentEditPreview>(previews.Count);
        var chars = 0L;
        for (var i = 0; i < previews.Count; i++)
        {
            var preview = previews[i];
            chars += preview.Proposed.Length;
            if (chars > MaxPreviewChars)
            {
                return McpResults.Failure(new OperationError(
                    ErrorCodes.LimitExceeded,
                    $"The proposed text is larger than {MaxPreviewChars} characters; commit to see the result or split the transaction."));
            }

            var edits = preview.Edits
                .Select(e => new TextEditResult(e.Range.Start, e.Range.End, e.NewText))
                .ToList();
            documents.Add(new DocumentEditPreview(open.Paths[i], preview.BaseVersion.Value, edits, preview.Proposed.GetText()));
        }

        return McpResults.Success(
            new TransactionPreview(id, documents),
            TransactionJsonContext.Default.TransactionPreview);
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
    /// Stages every change into one transaction. A failure disposes the transaction, so no partial stage is kept.
    /// </summary>
    private static OperationResult<EditTransaction> Stage(IReadOnlyList<TransactionChange> changes, Workspace workspace)
    {
        var transaction = new EditTransaction(workspace.Documents);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            var failure = Validate(change, seen);
            if (failure is not null)
            {
                transaction.Dispose();
                return failure;
            }

            var edits = new List<TextEdit>(change.Edits.Count);
            foreach (var edit in change.Edits)
            {
                edits.Add(TextEdit.Replace(edit.Offset, edit.Length, edit.Text));
            }

            var staged = transaction.Stage(change.Path, DocumentVersion.FromValue(change.ExpectedVersion), edits);
            if (!staged.IsSuccess)
            {
                transaction.Dispose();
                return staged.Error;
            }
        }

        return OperationResult<EditTransaction>.Success(transaction);
    }

    private static OperationError? Validate(TransactionChange change, HashSet<string> seen)
    {
        if (change.ExpectedVersion < 1)
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"expectedVersion for '{change.Path}' must be at least 1.");
        }

        if (change.Edits.Count > DocumentTools.MaxEdits)
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"'{change.Path}' has more than {DocumentTools.MaxEdits} edits.");
        }

        if (!seen.Add(change.Path))
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"'{change.Path}' appears in changes more than once.");
        }

        foreach (var edit in change.Edits)
        {
            if (edit.Offset < 0 || edit.Length < 0 || edit.Text is null)
            {
                return new OperationError(ErrorCodes.InvalidArgument, $"An edit to '{change.Path}' has a negative offset or length.");
            }
        }

        return null;
    }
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

/// <summary>Result of <c>begin_transaction</c>: the id to preview, commit or roll back, and the documents staged.</summary>
internal sealed record TransactionStarted(string TransactionId, IReadOnlyList<string> Documents);

/// <summary>One edit in a preview; offsets are UTF-16 in the document as it was staged.</summary>
internal sealed record TextEditResult(int Start, int End, string NewText);

/// <summary>One document's preview: its base version, the edits, and the full proposed text.</summary>
internal sealed record DocumentEditPreview(string Path, long BaseVersion, IReadOnlyList<TextEditResult> Edits, string Proposed);

/// <summary>Result of <c>preview_transaction</c>: the staged result, nothing written yet.</summary>
internal sealed record TransactionPreview(string TransactionId, IReadOnlyList<DocumentEditPreview> Documents);

/// <summary>Result of <c>commit_transaction</c>: each document with its new version.</summary>
internal sealed record TransactionCommitted(string TransactionId, IReadOnlyList<ChangedDocument> Documents);

/// <summary>Result of <c>rollback_transaction</c>.</summary>
internal sealed record TransactionState(string TransactionId, string State);

/// <summary>Result of <c>get_transaction_status</c>.</summary>
internal sealed record TransactionStatus(string TransactionId, string State, IReadOnlyList<string> Documents, int OpenTransactions);

/// <summary>The transaction tools' JSON contract (NativeAOT-safe, same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(BeginTransactionArgs))]
[JsonSerializable(typeof(TransactionIdArgs))]
[JsonSerializable(typeof(TransactionStarted))]
[JsonSerializable(typeof(TransactionPreview))]
[JsonSerializable(typeof(TransactionCommitted))]
[JsonSerializable(typeof(TransactionState))]
[JsonSerializable(typeof(TransactionStatus))]
internal sealed partial class TransactionJsonContext : JsonSerializerContext;
