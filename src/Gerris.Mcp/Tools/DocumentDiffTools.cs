using System.Globalization;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// G-253 unsaved changes: list the dirty open documents, and the changed lines of one document against its file on disk.
/// </summary>
internal static class DocumentDiffTools
{
    private const string UnsavedSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string DiffSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Open document, relative to the workspace root."},
          "cursor":{"type":"string","description":"nextCursor of the previous page; omit for the first page."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_unsaved_changes", UnsavedSchema, McpToolAdapters.Sync(UnsavedChanges), DocumentToolsJsonContext.Default.DocumentListResult),
        new("get_document_diff", DiffSchema, McpToolAdapters.Sync(Diff), DocumentToolsJsonContext.Default.DocumentDiffResult),
    ];

    private static CallToolResult UnsavedChanges(McpToolCall call) =>
        call.WithWorkspace(
            DocumentToolsJsonContext.Default.PageArgs,
            (args, workspace) => DocumentLifecycleTools.ListDocuments(
                workspace.Documents.OpenDocuments.Where(open => open.Document.IsDirty).ToList(),
                args.Cursor));

    private static CallToolResult Diff(McpToolCall call) =>
        call.WithWorkspace(DocumentToolsJsonContext.Default.DiffArgs, DiffPage);

    private static CallToolResult DiffPage(DiffArgs args, Workspace workspace)
    {
        var open = DocumentToolSupport.FindOpen(workspace, args.Path);
        if (!open.IsSuccess)
        {
            return McpResults.Failure(open.Error);
        }

        // Read the version before the diff: an edit that lands in between makes the next page stale, never mismatched.
        var version = open.Value.Document.Version.Value;
        var changes = DocumentDiff.AgainstSaved(open.Value);
        if (!changes.IsSuccess)
        {
            return McpResults.Failure(changes.Error);
        }

        var entries = changes.Value.Lines.Select(ToEntry).ToList();
        var page = McpPaging.Items(
            entries,
            version.ToString(CultureInfo.InvariantCulture),
            args.Cursor,
            DocumentToolsJsonContext.Default.DiffEntry);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new DocumentDiffResult(open.Value.Id.Path.Value, version, entries.Count, changes.Value.FinalNewlineChanged, page.Value.Items, page.Value.NextCursor),
            DocumentToolsJsonContext.Default.DocumentDiffResult);
    }

    private static DiffEntry ToEntry(DiffLine line)
    {
        var kind = line.Kind == DiffKind.Added ? "added" : "removed";
        if (line.Text.Length <= DocumentToolSupport.MaxDiffLineChars)
        {
            return new DiffEntry(kind, line.Line, line.Text, Truncated: false);
        }

        // Cut before a lone high surrogate so the text stays valid UTF-16.
        var cut = DocumentToolSupport.MaxDiffLineChars;
        if (char.IsHighSurrogate(line.Text[cut - 1]))
        {
            cut--;
        }

        return new DiffEntry(kind, line.Line, line.Text[..cut], Truncated: true);
    }
}
