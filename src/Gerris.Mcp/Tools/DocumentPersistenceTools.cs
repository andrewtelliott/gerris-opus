using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// G-252 persistence: save one document or every dirty one, and reload a document from disk. Saving refuses to
/// overwrite a file that changed on disk unless <c>force</c> is set; reloading refuses to drop unsaved changes unless
/// <c>discardChanges</c> is set. Both refusals keep the data.
/// </summary>
internal static class DocumentPersistenceTools
{
    private const string SaveSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document, relative to the workspace root."},
          "force":{"type":"boolean","description":"Overwrite even if the file changed on disk. Default false: such a save is a conflict."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string WorkspaceSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string ReloadSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document, relative to the workspace root."},
          "discardChanges":{"type":"boolean","description":"Replace unsaved changes with the file's content. Default false: a document with unsaved changes is refused."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("save_document", SaveSchema, McpToolAdapters.Sync(Save), DocumentToolsJsonContext.Default.DocumentVersionResult),
        new("save_all_documents", WorkspaceSchema, McpToolAdapters.Sync(SaveAll), DocumentToolsJsonContext.Default.SaveAllResult),
        new("reload_document", ReloadSchema, McpToolAdapters.Sync(Reload), DocumentToolsJsonContext.Default.DocumentVersionResult),
    ];

    private static CallToolResult Save(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.SaveDocumentArgs, SavePath);

    private static CallToolResult SavePath(SaveDocumentArgs args, Workspace workspace)
    {
        var open = DocumentToolSupport.FindOpen(workspace, args.Path);
        if (!open.IsSuccess)
        {
            return McpResults.Failure(open.Error);
        }

        var saved = workspace.Documents.Save(open.Value.Id, args.Force ?? false);
        return saved.IsSuccess
            ? McpResults.Success(
                new DocumentVersionResult(open.Value.Id.Path.Value, open.Value.Document.Version.Value),
                DocumentToolsJsonContext.Default.DocumentVersionResult)
            : McpResults.Failure(saved.Error);
    }

    private static CallToolResult SaveAll(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.WorkspaceOnlyArgs, (_, workspace) => SaveDirty(workspace));

    // Each dirty document is saved without force: one changed on disk is reported as a failure and left as it is.
    private static CallToolResult SaveDirty(Workspace workspace)
    {
        var dirty = workspace.Documents.OpenDocuments.Where(open => open.Document.IsDirty).ToList();
        var saved = 0;
        var failures = new List<SaveFailure>();
        var failedCount = 0;
        foreach (var open in dirty)
        {
            var result = workspace.Documents.Save(open.Id, force: false);
            if (result.IsSuccess)
            {
                saved++;
                continue;
            }

            failedCount++;
            if (failures.Count < DocumentToolSupport.MaxSaveFailures)
            {
                failures.Add(new SaveFailure(open.Id.Path.Value, result.Error!.Code, result.Error.Message));
            }
        }

        return McpResults.Success(new SaveAllResult(saved, failedCount, failures), DocumentToolsJsonContext.Default.SaveAllResult);
    }

    private static CallToolResult Reload(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.ReloadDocumentArgs, ReloadPath);

    private static CallToolResult ReloadPath(ReloadDocumentArgs args, Workspace workspace)
    {
        var open = DocumentToolSupport.FindOpen(workspace, args.Path);
        if (!open.IsSuccess)
        {
            return McpResults.Failure(open.Error);
        }

        var reloaded = workspace.Documents.Reload(open.Value.Id, args.DiscardChanges ?? false);
        return McpResults.From(
            reloaded.Map(change => new DocumentVersionResult(open.Value.Id.Path.Value, change.NewVersion.Value)),
            DocumentToolsJsonContext.Default.DocumentVersionResult);
    }
}
