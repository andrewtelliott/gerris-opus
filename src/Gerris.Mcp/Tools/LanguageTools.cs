using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Languages.Lsp;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// The language-server tools: document symbols, workspace symbol search, the diagnostics the server published, and the
/// state of a document's language server. Symbol requests and diagnostics go through the document's session, so an
/// untrusted workspace or an unconfigured server fails explicitly; the status tool reports those states instead.
/// </summary>
internal static class LanguageTools
{
    private const string DocumentPagedSchema =
        "{\"type\":\"object\",\"properties\":{" + CompletionTools.DocumentProperties + "," + """
          "cursor":{"type":"string","description":"nextCursor of the previous page."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string WorkspaceSymbolSchema =
        "{\"type\":\"object\",\"properties\":{" + CompletionTools.DocumentProperties + "," + """
          "query":{"type":"string","description":"Symbol name or fragment to search for."},
          "cursor":{"type":"string","description":"nextCursor of the previous page."}
        },"required":["workspaceId","path","query"],"additionalProperties":false}
        """;

    private const string StatusSchema =
        "{\"type\":\"object\",\"properties\":{" + CompletionTools.DocumentProperties + "},\"required\":[\"workspaceId\",\"path\"],\"additionalProperties\":false}";

    private delegate ValueTask<CallToolResult> SessionBody<in T>(T args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken);

    /// <summary>The language tools this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_document_symbols", DocumentPagedSchema, (call, ct) => WithSession(call, LanguageJsonContext.Default.SymbolArgs, DocumentSymbolsBody, ct), LanguageJsonContext.Default.SymbolResult),
        new("search_workspace_symbols", WorkspaceSymbolSchema, (call, ct) => WithSession(call, LanguageJsonContext.Default.WorkspaceSymbolArgs, WorkspaceSymbolsBody, ct), LanguageJsonContext.Default.SymbolResult),
        new("get_diagnostics", DocumentPagedSchema, (call, ct) => WithSession(call, LanguageJsonContext.Default.DiagnosticArgs, DiagnosticsBody, ct), LanguageJsonContext.Default.DiagnosticResult),
        new("get_language_server_status", StatusSchema, (call, ct) => StatusTool(call, ct), LanguageJsonContext.Default.LanguageStatusResult),
    ];

    private static ValueTask<CallToolResult> WithSession<T>(McpToolCall call, JsonTypeInfo<T> contract, SessionBody<T> body, CancellationToken cancellationToken)
        where T : IDocumentArguments =>
        call.WithWorkspaceAsync(
            contract,
            (args, workspace, token) => RunSessionAsync(call.Session.Engine, args, workspace, body, token),
            cancellationToken);

    private static async ValueTask<CallToolResult> RunSessionAsync<T>(GerrisEngine engine, T args, Workspace workspace, SessionBody<T> body, CancellationToken cancellationToken)
        where T : IDocumentArguments
    {
        var opened = workspace.Documents.Open(args.Path);
        if (!opened.IsSuccess)
        {
            return McpResults.Failure(opened.Error);
        }

        if (!opened.Value.Mode.AllowsExpensiveFeatures())
        {
            return McpResults.Failure(McpResults.LargeFile());
        }

        var session = await engine.LanguageSessions.GetAsync(workspace.Root, opened.Value.Location.Absolute).ConfigureAwait(false);
        if (!session.IsSuccess)
        {
            return McpResults.Failure(session.Error);
        }

        return await body(args, opened.Value, workspace.Root, session.Value, CompletionTools.OpenSnapshotsOf(workspace), cancellationToken).ConfigureAwait(false);
    }

    private static ValueTask<CallToolResult> StatusTool(McpToolCall call, CancellationToken cancellationToken) =>
        call.WithWorkspaceAsync(
            LanguageJsonContext.Default.LanguageStatusArgs,
            (args, workspace, _) => StatusBody(call.Session.Engine, args, workspace),
            cancellationToken);

    private static ValueTask<CallToolResult> StatusBody(GerrisEngine engine, LanguageStatusArgs args, Workspace workspace)
    {
        var opened = workspace.Documents.Open(args.Path);
        if (!opened.IsSuccess)
        {
            return ValueTask.FromResult(McpResults.Failure(opened.Error));
        }

        if (!opened.Value.Mode.AllowsExpensiveFeatures())
        {
            return ValueTask.FromResult(McpResults.Failure(McpResults.LargeFile()));
        }

        var status = engine.LanguageSessions.StatusOf(workspace.Root, opened.Value.Location.Absolute);
        return ValueTask.FromResult(McpResults.Success(
            new LanguageStatusResult(args.Path, status.LanguageId, status.HasServer, status.Trusted, status.IsRunning, status.Failure?.Code, status.Failure?.Message),
            LanguageJsonContext.Default.LanguageStatusResult));
    }

    private static async ValueTask<CallToolResult> DocumentSymbolsBody(SymbolArgs args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken)
    {
        var symbols = await LanguageFeatures.DocumentSymbolsAsync(session, document.Document, document.Location.Absolute, root, openSnapshot, cancellationToken).ConfigureAwait(false);
        return symbols.IsSuccess ? SymbolPage(args.Path, args.Cursor, symbols.Value!) : McpResults.Failure(symbols.Error);
    }

    private static async ValueTask<CallToolResult> WorkspaceSymbolsBody(WorkspaceSymbolArgs args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken)
    {
        var symbols = await LanguageFeatures.WorkspaceSymbolsAsync(session, document.Document, document.Location.Absolute, root, args.Query, openSnapshot, cancellationToken).ConfigureAwait(false);
        return symbols.IsSuccess ? SymbolPage(args.Path, args.Cursor, symbols.Value!) : McpResults.Failure(symbols.Error);
    }

    private static CallToolResult SymbolPage(string path, string? cursor, SymbolList list)
    {
        var rows = list.Items.Select(item => new SymbolRow(item.Name, item.Kind, item.ContainerName, item.Path, item.IsExternal, item.Depth, item.Start is { } start ? TextPosition.From(start) : null, item.End is { } end ? TextPosition.From(end) : null, TextPosition.LengthOf(item.Start, item.End))).ToList();
        var page = McpPaging.Items(rows, list.Version.ToString(CultureInfo.InvariantCulture), cursor, LanguageJsonContext.Default.SymbolRow);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new SymbolResult(path, list.Version, list.DroppedItems, page.Value!.Items, page.Value.NextCursor),
            LanguageJsonContext.Default.SymbolResult);
    }

    private static async ValueTask<CallToolResult> DiagnosticsBody(DiagnosticArgs args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken)
    {
        var version = document.Document.Version.Value;
        var diagnostics = await LanguageFeatures.DiagnosticsAsync(session, document.Document, document.Location.Absolute, openSnapshot, cancellationToken).ConfigureAwait(false);
        if (!diagnostics.IsSuccess)
        {
            return McpResults.Failure(diagnostics.Error);
        }

        var rows = diagnostics.Value!.Select(diagnostic => new DiagnosticRow(diagnostic.Severity, diagnostic.Message, diagnostic.Code, diagnostic.Source, TextPosition.From(diagnostic.Start), TextPosition.From(diagnostic.End), TextPosition.LengthOf(diagnostic.Start, diagnostic.End))).ToList();
        var page = McpPaging.Items(rows, version.ToString(CultureInfo.InvariantCulture), args.Cursor, LanguageJsonContext.Default.DiagnosticRow);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new DiagnosticResult(args.Path, version, page.Value!.Items, page.Value.NextCursor),
            LanguageJsonContext.Default.DiagnosticResult);
    }
}
