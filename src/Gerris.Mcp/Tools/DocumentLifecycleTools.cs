using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// G-249 document lifecycle: open and close documents in the workspace the session resolves, and list them. These are
/// the same <see cref="DocumentRegistry"/> entries the desktop UI shows.
/// </summary>
internal static class DocumentLifecycleTools
{
    private const string OpenSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"File to open, relative to the workspace root."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string CloseSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document to close, relative to the workspace root."},
          "unsavedPolicy":{"type":"string","enum":["reject","discard","save"],"description":"What to do when the document has unsaved changes. Default reject, which keeps it open. discard and save need the edit scope."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string ListSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string InfoSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document, relative to the workspace root."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("open_document", OpenSchema, McpToolAdapters.Sync(Open), DocumentToolsJsonContext.Default.DocumentState),
        new("close_document", CloseSchema, McpToolAdapters.Sync(Close), DocumentToolsJsonContext.Default.DocumentPathResult),
        new("list_open_documents", ListSchema, McpToolAdapters.Sync(ListOpen), DocumentToolsJsonContext.Default.DocumentListResult),
        new("get_document_info", InfoSchema, McpToolAdapters.Sync(Info), DocumentToolsJsonContext.Default.DocumentInfo),
    ];

    /// <summary>
    /// One page of <paramref name="documents"/> as <c>list_open_documents</c> returns it. The cursor is bound to the
    /// listing's state, so a page requested after any document changed is <c>stale_version</c>.
    /// </summary>
    internal static CallToolResult ListDocuments(IReadOnlyList<OpenDocument> documents, string? cursor)
    {
        var states = documents.Select(DocumentToolSupport.Describe).ToList();
        var page = McpPaging.Items(states, DocumentToolSupport.ListingVersion(documents), cursor, DocumentToolsJsonContext.Default.DocumentState);
        return McpResults.From(
            page.Map(items => new DocumentListResult(items.Items, items.NextCursor)),
            DocumentToolsJsonContext.Default.DocumentListResult);
    }

    private static CallToolResult Open(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.DocumentPathArgs, OpenPath);

    private static CallToolResult OpenPath(DocumentPathArgs args, Workspace workspace) =>
        McpResults.From(
            workspace.Documents.Open(args.Path).Map(DocumentToolSupport.Describe),
            DocumentToolsJsonContext.Default.DocumentState);

    private static CallToolResult Close(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.CloseDocumentArgs, (args, workspace) => CloseDocument(call.Session.Scopes, args, workspace));

    private static CallToolResult CloseDocument(McpScopes scopes, CloseDocumentArgs args, Workspace workspace)
    {
        var policy = args.UnsavedPolicy switch
        {
            null or "reject" => DirtyClosePolicy.Reject,
            "discard" => DirtyClosePolicy.Discard,
            "save" => DirtyClosePolicy.Save,
            _ => (DirtyClosePolicy?)null,
        };
        if (policy is null)
        {
            return DocumentToolSupport.Invalid("unsavedPolicy must be reject, discard or save.");
        }

        var open = DocumentToolSupport.FindOpen(workspace, args.Path);
        if (!open.IsSuccess)
        {
            return McpResults.Failure(open.Error);
        }

        // Discarding or saving unsaved text changes the file or throws the text away, so it is an edit.
        if (open.Value.Document.IsDirty && policy != DirtyClosePolicy.Reject && (scopes & McpScopes.Edit) == 0)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.PermissionDenied, "Closing a document with unsaved changes by discard or save needs the edit scope."));
        }

        var closed = workspace.Documents.Close(open.Value.Id, policy.Value);
        return closed.IsSuccess
            ? McpResults.Success(new DocumentPathResult(open.Value.Id.Path.Value), DocumentToolsJsonContext.Default.DocumentPathResult)
            : McpResults.Failure(closed.Error);
    }

    private static CallToolResult ListOpen(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.PageArgs, (args, workspace) => ListDocuments(workspace.Documents.OpenDocuments, args.Cursor));

    private static CallToolResult Info(McpToolCall call) =>
        call.WithWorkspace(
            DocumentToolsJsonContext.Default.DocumentPathArgs,
            (args, workspace) => McpResults.From(
                DocumentToolSupport.FindOpen(workspace, args.Path).Map(open => DescribeWithLanguage(open, call.Session.LanguageIdOf(open.Id.Path.Value))),
                DocumentToolsJsonContext.Default.DocumentInfo));

    private static DocumentInfo DescribeWithLanguage(OpenDocument open, string language)
    {
        var state = DocumentToolSupport.Describe(open);
        return new DocumentInfo(state.Path, state.Version, state.Dirty, state.Mode, state.Encoding, state.LineEnding, language);
    }
}
