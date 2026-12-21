using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// G-251 document edits: replace an open document's whole text, and step its undo and redo history. Each call goes
/// through the same <see cref="Document"/> the UI edits, so the UI's undo stack sees these changes.
/// </summary>
internal static class DocumentEditTools
{
    private const string ReplaceSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document, relative to the workspace root."},
          "expectedVersion":{"type":"integer","minimum":1,"description":"Version the new text was computed against (get_document_version or read_document)."},
          "text":{"type":"string","description":"The complete new text of the document."}
        },"required":["workspaceId","path","expectedVersion","text"],"additionalProperties":false}
        """;

    private const string HistorySchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document, relative to the workspace root."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("replace_document", ReplaceSchema, McpToolAdapters.Sync(Replace), DocumentToolsJsonContext.Default.DocumentVersionResult),
        new("undo_edit", HistorySchema, McpToolAdapters.Sync(Undo), DocumentToolsJsonContext.Default.DocumentVersionResult),
        new("redo_edit", HistorySchema, McpToolAdapters.Sync(Redo), DocumentToolsJsonContext.Default.DocumentVersionResult),
    ];

    private static CallToolResult Replace(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.ReplaceDocumentArgs, ReplaceText);

    private static CallToolResult ReplaceText(ReplaceDocumentArgs args, Workspace workspace)
    {
        if (args.ExpectedVersion < 1)
        {
            return DocumentToolSupport.Invalid("expectedVersion must be 1 or greater.");
        }

        if (args.Text.Length > DocumentToolSupport.MaxTextChars)
        {
            return DocumentToolSupport.Invalid($"text must be at most {DocumentToolSupport.MaxTextChars} characters.");
        }

        var open = DocumentToolSupport.FindOpen(workspace, args.Path);
        if (!open.IsSuccess)
        {
            return McpResults.Failure(open.Error);
        }

        // The whole-text range is only valid for the version the caller named; check before reading its length.
        var (version, snapshot) = open.Value.Document.Current;
        if (version.Value != args.ExpectedVersion)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.StaleVersion, $"The document is at version {version.Value}, not {args.ExpectedVersion}. Read it again."));
        }

        var change = open.Value.Document.ApplyEdits(
            DocumentVersion.FromValue(args.ExpectedVersion),
            [TextEdit.Replace(0, snapshot.Length, args.Text)]);
        return McpResults.From(change.Map(Changed(open.Value)), DocumentToolsJsonContext.Default.DocumentVersionResult);
    }

    private static CallToolResult Undo(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.DocumentPathArgs, (args, workspace) => Step(args, workspace, step: true));

    private static CallToolResult Redo(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.DocumentPathArgs, (args, workspace) => Step(args, workspace, step: false));

    private static CallToolResult Step(DocumentPathArgs args, Workspace workspace, bool step)
    {
        var open = DocumentToolSupport.FindOpen(workspace, args.Path);
        if (!open.IsSuccess)
        {
            return McpResults.Failure(open.Error);
        }

        var change = step ? open.Value.Document.Undo() : open.Value.Document.Redo();
        return McpResults.From(change.Map(Changed(open.Value)), DocumentToolsJsonContext.Default.DocumentVersionResult);
    }

    private static Func<DocumentChange, DocumentVersionResult> Changed(OpenDocument open) =>
        change => new DocumentVersionResult(open.Id.Path.Value, change.NewVersion.Value);
}
