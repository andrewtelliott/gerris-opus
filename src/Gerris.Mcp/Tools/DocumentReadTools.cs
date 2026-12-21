using Gerris.Core.Documents;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>G-250 document reads: a bounded range by UTF-16 offset, and the current version of an open document.</summary>
internal static class DocumentReadTools
{
    private const string RangeSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document, relative to the workspace root."},
          "offset":{"type":"integer","minimum":0,"description":"Start, in UTF-16 code units from the start of the document."},
          "length":{"type":"integer","minimum":0,"maximum":1048576,"description":"Code units to read. Must not split a surrogate pair."},
          "cursor":{"type":"string","description":"nextCursor of the previous slice of this range; omit for the first slice."}
        },"required":["workspaceId","path","offset","length"],"additionalProperties":false}
        """;

    private const string VersionSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document, relative to the workspace root."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("read_document_range", RangeSchema, McpToolAdapters.Sync(ReadRange), DocumentToolsJsonContext.Default.DocumentRangeResult),
        new("get_document_version", VersionSchema, McpToolAdapters.Sync(GetVersion), DocumentToolsJsonContext.Default.DocumentVersionResult),
    ];

    private static CallToolResult ReadRange(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.ReadRangeArgs, ReadRangePage);

    private static CallToolResult ReadRangePage(ReadRangeArgs args, Workspace workspace)
    {
        var open = DocumentToolSupport.FindOpen(workspace, args.Path);
        if (!open.IsSuccess)
        {
            return McpResults.Failure(open.Error);
        }

        var (version, snapshot) = open.Value.Document.Current;
        var range = DocumentRange.Read(snapshot, args.Offset, args.Length);
        if (!range.IsSuccess)
        {
            return McpResults.Failure(range.Error);
        }

        // The cursor is bound to the version and the range, so a slice from an edited document or another range is stale.
        var page = McpPaging.Text(range.Value, $"{version.Value}:{args.Offset}:{args.Length}", args.Cursor);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new DocumentRangeResult(open.Value.Id.Path.Value, version.Value, page.Value.Text, page.Value.NextCursor),
            DocumentToolsJsonContext.Default.DocumentRangeResult);
    }

    private static CallToolResult GetVersion(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.DocumentPathArgs, GetVersionOf);

    private static CallToolResult GetVersionOf(DocumentPathArgs args, Workspace workspace)
    {
        var open = DocumentToolSupport.FindOpen(workspace, args.Path);
        return open.IsSuccess
            ? McpResults.Success(
                new DocumentVersionResult(open.Value.Id.Path.Value, open.Value.Document.Version.Value),
                DocumentToolsJsonContext.Default.DocumentVersionResult)
            : McpResults.Failure(open.Error);
    }
}
