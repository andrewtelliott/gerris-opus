using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-260: the symbol, diagnostics and status tools over the official MCP client. A demo language server (the fake
/// process) answers one symbol per request, names external targets for a document that starts with
/// <c>outside-target</c>, and publishes one error for a document that starts with <c>diagnostic-target</c>.
/// </summary>
[TestClass]
public sealed class McpSymbolToolsTests
{
    [TestMethod]
    public async Task GetDocumentSymbols_ServerDocument_ReturnsSymbolInDocument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_symbols", Args(workspaceId, "a.demo"), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        Assert.AreEqual("Demo", item.GetProperty("name").GetString());
        Assert.AreEqual(12, item.GetProperty("kind").GetInt32());
        Assert.AreEqual("a.demo", item.GetProperty("path").GetString());
        Assert.AreEqual(1, item.GetProperty("start").GetProperty("line").GetInt32());
    }

    [TestMethod]
    public async Task GetDocumentSymbols_Utf8Server_ReportsUtf16Columns()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "é😀x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp, "demoUtf8");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_symbols", Args(workspaceId, "a.demo"), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        // The server counts UTF-8 bytes: its "x" is at bytes 6 to 7, which is UTF-16 offsets 3 to 4 after "é😀", so 1-based columns 4 to 5.
        Assert.AreEqual(4, item.GetProperty("start").GetProperty("column").GetInt32());
        Assert.AreEqual(5, item.GetProperty("end").GetProperty("column").GetInt32());
        Assert.IsFalse(item.GetProperty("start").GetProperty("characterUnknown").GetBoolean());
    }

    [TestMethod]
    public async Task GetDocumentSymbols_UntrustedWorkspace_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_symbols", Args(workspaceId, "a.demo"), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError == true);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetDocumentSymbols_PlainTextFile_ReturnsProviderUnavailable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/notes.txt", "plain text\n");
        temp.CreateDirectory("data");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        Assert.IsTrue(engine.Trust!.Grant(WorkspaceRoot.Open(temp.PathOf("proj")).Value!).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_symbols", Args(workspaceId, "notes.txt"), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError == true);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SearchWorkspaceSymbols_ServerDocument_ReturnsWorkspaceSymbol()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("search_workspace_symbols", Args(workspaceId, "a.demo", ("query", "Dem")), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        Assert.AreEqual("Demo", item.GetProperty("name").GetString());
        Assert.AreEqual("a.demo", item.GetProperty("path").GetString());
        Assert.IsFalse(item.GetProperty("isExternal").GetBoolean());
    }

    [TestMethod]
    public async Task SearchWorkspaceSymbols_OverlongQuery_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("search_workspace_symbols", Args(workspaceId, "a.demo", ("query", new string('a', SymbolFeatureMaxQueryLength + 1))), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError == true);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SearchWorkspaceSymbols_ExternalTarget_MasksLocation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var document = workspace.Documents.Open("a.demo").Value!.Document;
        Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "outside-target ")]).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("search_workspace_symbols", Args(workspaceId, "a.demo", ("query", "Demo")), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        Assert.IsTrue(item.GetProperty("isExternal").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, item.GetProperty("path").ValueKind);
        Assert.IsFalse(Structured(result).GetRawText().Contains("elsewhere", StringComparison.Ordinal));
        Assert.IsTrue(item.GetProperty("start").GetProperty("characterUnknown").GetBoolean());
    }

    [TestMethod]
    public async Task GetDiagnostics_PublishedError_ReturnsItem()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "diagnostic-target\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        // The symbol request starts the server and round-trips, so the publish sent on open is stored before the reply.
        Assert.IsFalse((await client.CallToolAsync("get_document_symbols", Args(workspaceId, "a.demo"), cancellationToken: cts.Token)).IsError == true);

        var result = await client.CallToolAsync("get_diagnostics", Args(workspaceId, "a.demo"), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        Assert.AreEqual("broken", item.GetProperty("message").GetString());
        Assert.AreEqual("demo", item.GetProperty("source").GetString());
        Assert.AreEqual(4, item.GetProperty("end").GetProperty("column").GetInt32());
    }

    [TestMethod]
    public async Task GetDiagnostics_UntrustedWorkspace_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "diagnostic-target\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_diagnostics", Args(workspaceId, "a.demo"), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError == true);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetLanguageServerStatus_ConfiguredTrustedWorkspace_NotRunningBeforeFirstRequest()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_language_server_status", Args(workspaceId, "a.demo"), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var status = Structured(result);
        Assert.IsTrue(status.GetProperty("hasServer").GetBoolean());
        Assert.IsTrue(status.GetProperty("trusted").GetBoolean());
        Assert.IsFalse(status.GetProperty("isRunning").GetBoolean());
    }

    [TestMethod]
    public async Task GetLanguageServerStatus_AfterSymbolRequest_ReportsRunning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        Assert.IsFalse((await client.CallToolAsync("get_document_symbols", Args(workspaceId, "a.demo"), cancellationToken: cts.Token)).IsError == true);

        var result = await client.CallToolAsync("get_language_server_status", Args(workspaceId, "a.demo"), cancellationToken: cts.Token);

        Assert.IsTrue(Structured(result).GetProperty("isRunning").GetBoolean());
    }

    [TestMethod]
    public async Task GetLanguageServerStatus_UntrustedWorkspace_ReportsUntrustedWithoutError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_language_server_status", Args(workspaceId, "a.demo"), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var status = Structured(result);
        Assert.IsFalse(status.GetProperty("trusted").GetBoolean());
        Assert.IsFalse(status.GetProperty("isRunning").GetBoolean());
    }

    [TestMethod]
    public async Task GetLanguageServerStatus_PlainTextFile_ReportsNoServer()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/notes.txt", "plain text\n");
        temp.CreateDirectory("data");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        Assert.IsTrue(engine.Trust!.Grant(WorkspaceRoot.Open(temp.PathOf("proj")).Value!).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_language_server_status", Args(workspaceId, "notes.txt"), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        Assert.IsFalse(Structured(result).GetProperty("hasServer").GetBoolean());
    }

    private const int SymbolFeatureMaxQueryLength = 256;

    private static void WriteUserLanguage(TempWorkspace temp, string label = "demoItem")
    {
        var server = $", \"languageServer\": {{ \"command\": {JsonSerializer.Serialize(FakeProcess.ExecutablePath)}, \"args\": [\"lsp:{label}\"] }}";
        temp.WriteText("data/languages/demo.json", $"{{ \"id\": \"demo\", \"name\": \"Demo\", \"extensions\": [\".demo\"]{server} }}");
        temp.WriteText("data/languages/demo.tmLanguage.json", """{ "scopeName": "source.demo", "patterns": [] }""");
    }

    private static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken cancellationToken)
    {
        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken);
        return Structured(workspace).GetProperty("workspaceId").GetString()!;
    }

    private static Dictionary<string, object?> Args(string workspaceId, string path, params (string Key, object? Value)[] extra)
    {
        var args = new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = path };
        foreach (var (key, value) in extra)
        {
            args[key] = value;
        }

        return args;
    }

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
