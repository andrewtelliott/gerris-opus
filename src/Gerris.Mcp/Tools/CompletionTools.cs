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
/// Language feature tool rows (G-258): completions, hover and signature help at a caret of an open document. Each call
/// runs on the language session the engine keeps for the document's workspace, so the answer is for the document's
/// current version, not the file on disk.
/// </summary>
internal static class CompletionTools
{
    internal const string DocumentProperties =
        """
        "workspaceId":{"type":"string","description":"Id from get_workspace."},
        "path":{"type":"string","description":"Path of the document, relative to the workspace root."},
        "offset":{"type":"integer","minimum":0,"description":"UTF-16 offset of the caret in the document, from 0."}
        """;

    private const string CompletionsSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "cursor":{"type":"string","description":"nextCursor of the previous page."}
        },"required":["workspaceId","path","offset"],"additionalProperties":false}
        """;

    private const string HoverSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "cursor":{"type":"string","description":"nextCursor of the previous page of hover text."}
        },"required":["workspaceId","path","offset"],"additionalProperties":false}
        """;

    private const string SignatureSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "},\"required\":[\"workspaceId\",\"path\",\"offset\"],\"additionalProperties\":false}";

    /// <summary>
    /// The body of one language tool: runs with the document and the session the call resolved. <paramref name="openSnapshot"/>
    /// is <see cref="OpenSnapshotsOf"/> for the call's workspace.
    /// </summary>
    internal delegate ValueTask<CallToolResult> CaretBody<in T>(T args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken);

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_completions", CompletionsSchema, (call, ct) => WithSession(call, CompletionJsonContext.Default.CompletionArgs, CompletionsBody, ct), CompletionJsonContext.Default.CompletionResult),
        new("get_hover_information", HoverSchema, (call, ct) => WithSession(call, CompletionJsonContext.Default.HoverArgs, HoverBody, ct), CompletionJsonContext.Default.HoverResult),
        new("get_signature_help", SignatureSchema, (call, ct) => WithSession(call, CompletionJsonContext.Default.SignatureArgs, SignatureBody, ct), CompletionJsonContext.Default.SignatureResult),
    ];

    /// <summary>Opens the document, resolves its language session, and runs <paramref name="body"/>.</summary>
    internal static ValueTask<CallToolResult> WithSession<T>(McpToolCall call, JsonTypeInfo<T> contract, CaretBody<T> body, CancellationToken cancellationToken)
        where T : ICaretArguments =>
        call.WithWorkspaceAsync(
            contract,
            (args, workspace, token) => RunAsync(call.Session.Engine, args, workspace, body, token),
            cancellationToken);

    /// <summary>
    /// The live snapshot of the open document at an absolute path in <paramref name="workspace"/>, or null when no document
    /// there is open, so a language feature reads that file from disk.
    /// </summary>
    internal static Func<AbsolutePath, TextSnapshot?> OpenSnapshotsOf(Workspace workspace) => path =>
        path.TryGetRelativeTo(workspace.Root.Path, workspace.Root.Rules, out var relative) &&
        workspace.Documents.Find(relative.Value) is { } open
            ? open.Document.Snapshot
            : null;

    private static async ValueTask<CallToolResult> RunAsync<T>(GerrisEngine engine, T args, Workspace workspace, CaretBody<T> body, CancellationToken cancellationToken)
        where T : ICaretArguments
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

        return await body(args, opened.Value, workspace.Root, session.Value, OpenSnapshotsOf(workspace), cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CallToolResult> CompletionsBody(CompletionArgs args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken)
    {
        var list = await LanguageFeatures.CompleteAsync(session, document.Document, document.Location.Absolute, args.Offset, cancellationToken).ConfigureAwait(false);
        if (!list.IsSuccess)
        {
            return McpResults.Failure(list.Error);
        }

        var completions = list.Value!;
        var page = McpPaging.Items(completions.Entries, completions.Version.ToString(CultureInfo.InvariantCulture), args.Cursor, CompletionJsonContext.Default.CompletionEntry);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new CompletionResult(args.Path, completions.Version, completions.IsIncomplete, completions.ReplaceStart, page.Value!.Items, page.Value.NextCursor),
            CompletionJsonContext.Default.CompletionResult);
    }

    private static async ValueTask<CallToolResult> HoverBody(HoverArgs args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken)
    {
        var hover = await LanguageFeatures.HoverAsync(session, document.Document, document.Location.Absolute, args.Offset, cancellationToken).ConfigureAwait(false);
        if (!hover.IsSuccess)
        {
            return McpResults.Failure(hover.Error);
        }

        var version = document.Document.Version.Value;
        if (hover.Value is null)
        {
            return McpResults.Success(new HoverResult(args.Path, version, false, null, null), CompletionJsonContext.Default.HoverResult);
        }

        var page = McpPaging.Text(hover.Value.Text, version.ToString(CultureInfo.InvariantCulture), args.Cursor);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new HoverResult(args.Path, version, hover.Value.IsMarkdown, page.Value!.Text, page.Value.NextCursor),
            CompletionJsonContext.Default.HoverResult);
    }

    private static async ValueTask<CallToolResult> SignatureBody(SignatureArgs args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken)
    {
        var help = await LanguageFeatures.SignatureHelpAsync(session, document.Document, document.Location.Absolute, args.Offset, cancellationToken).ConfigureAwait(false);
        if (!help.IsSuccess)
        {
            return McpResults.Failure(help.Error);
        }

        var version = document.Document.Version.Value;
        if (help.Value is null)
        {
            return McpResults.Success(new SignatureResult(args.Path, version, null, null), CompletionJsonContext.Default.SignatureResult);
        }

        var active = help.Value.ActiveParameter;
        var range = active.IsEmpty ? null : new OffsetRange(active.Start, active.End);
        return McpResults.Success(new SignatureResult(args.Path, version, help.Value.Label, range), CompletionJsonContext.Default.SignatureResult);
    }
}
