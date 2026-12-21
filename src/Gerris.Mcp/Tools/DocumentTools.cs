using Gerris.Core.Documents;
using Gerris.Core.Results;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Document tool rows (G-241 docs, G-235 binding): read and edit the same open <see cref="Gerris.Core.Documents.Document"/>
/// instances the desktop UI edits, through the workspace the session resolves.
/// </summary>
internal static class DocumentTools
{
    /// <summary>Lines returned when a call names no <c>maxLines</c>.</summary>
    internal const int DefaultPageLines = 200;

    /// <summary>Largest page <c>read_document</c> returns, in lines: bounds the response size.</summary>
    internal const int MaxPageLines = 1000;

    /// <summary>Most edits one <c>apply_edits</c> call may carry: bounds the request size.</summary>
    internal const int MaxEdits = 1000;

    private const string ReadDocumentSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Path of the document, relative to the workspace root."},
          "startLine":{"type":"integer","minimum":1,"description":"First line to return, 1-based. Default 1."},
          "maxLines":{"type":"integer","minimum":1,"maximum":1000,"description":"Lines to return. Default 200."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string ApplyEditsSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Path of an open document, relative to the workspace root."},
          "expectedVersion":{"type":"integer","minimum":1,"description":"Version the edits were computed against (read_document)."},
          "edits":{"type":"array","maxItems":1000,"description":"Applied as one batch; offsets and lengths are UTF-16 code units of the version above.",
            "items":{"type":"object","properties":{
              "offset":{"type":"integer","minimum":0},
              "length":{"type":"integer","minimum":0},
              "text":{"type":"string"}
            },"required":["offset","length","text"],"additionalProperties":false}}
        },"required":["workspaceId","path","expectedVersion","edits"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("read_document", ReadDocumentSchema, ReadDocument),
        new("apply_edits", ApplyEditsSchema, ApplyEdits),
    ];

    private static CallToolResult ReadDocument(McpToolCall call)
    {
        var bound = call.Bind(McpJsonContext.Default.ReadDocumentArgs);
        if (!bound.IsSuccess)
        {
            return McpResults.Failure(bound.Error);
        }

        var args = bound.Value;
        var workspace = call.Session.Resolve(args.WorkspaceId);
        if (!workspace.IsSuccess)
        {
            return McpResults.Failure(workspace.Error);
        }

        var startLine = args.StartLine ?? 1;
        var maxLines = args.MaxLines ?? DefaultPageLines;
        if (startLine < 1)
        {
            return Invalid("startLine must be 1 or greater.");
        }

        if (maxLines is < 1 or > MaxPageLines)
        {
            return Invalid($"maxLines must be between 1 and {MaxPageLines}.");
        }

        var opened = workspace.Value.Documents.Open(args.Path);
        if (!opened.IsSuccess)
        {
            return McpResults.Failure(opened.Error);
        }

        var (version, snapshot) = opened.Value.Document.Current;
        var totalLines = snapshot.LineCount;
        if (startLine > totalLines)
        {
            return Invalid($"startLine {startLine} is past the last line ({totalLines}).");
        }

        var first = startLine - 1;
        var end = Math.Min(totalLines, first + maxLines);
        var start = snapshot.GetLineStart(first);
        var stop = end == totalLines ? snapshot.Length : snapshot.GetLineStart(end);
        var page = new DocumentText(
            opened.Value.Id.Path.Value,
            version.Value,
            snapshot.GetText(start, stop - start),
            startLine,
            end - first,
            totalLines,
            end < totalLines);
        return McpResults.Success(page, McpJsonContext.Default.DocumentText);
    }

    private static CallToolResult ApplyEdits(McpToolCall call)
    {
        var bound = call.Bind(McpJsonContext.Default.ApplyEditsArgs);
        if (!bound.IsSuccess)
        {
            return McpResults.Failure(bound.Error);
        }

        var args = bound.Value;
        var workspace = call.Session.Resolve(args.WorkspaceId);
        if (!workspace.IsSuccess)
        {
            return McpResults.Failure(workspace.Error);
        }

        if (args.ExpectedVersion < 1)
        {
            return Invalid("expectedVersion must be 1 or greater.");
        }

        if (args.Edits is null || args.Edits.Length > MaxEdits)
        {
            return Invalid($"edits must be an array of at most {MaxEdits} items.");
        }

        var edits = new TextEdit[args.Edits.Length];
        for (var i = 0; i < edits.Length; i++)
        {
            var edit = args.Edits[i];
            if (edit.Offset < 0 || edit.Length < 0 || edit.Text is null)
            {
                return Invalid($"edits[{i}] needs offset >= 0, length >= 0 and text.");
            }

            edits[i] = TextEdit.Replace(edit.Offset, edit.Length, edit.Text);
        }

        var open = workspace.Value.Documents.Find(args.Path);
        if (open is null)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.NotFound, "The document is not open. Read it with read_document first."));
        }

        var change = open.Document.ApplyEdits(DocumentVersion.FromValue(args.ExpectedVersion), edits);
        if (!change.IsSuccess)
        {
            return McpResults.Failure(change.Error);
        }

        return McpResults.Success(
            new DocumentVersionResult(open.Id.Path.Value, change.Value.NewVersion.Value),
            McpJsonContext.Default.DocumentVersionResult);
    }

    private static CallToolResult Invalid(string message) =>
        McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));
}
