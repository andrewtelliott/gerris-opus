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
/// G-259: the navigation tools go through the engine's language sessions. The success path needs a running server
/// and is covered by the language tests; here the trust check, the missing server and the missing document answer with
/// their stable error codes over the official MCP client.
/// </summary>
[TestClass]
public sealed class McpNavigationToolsTests
{
    [TestMethod]
    public async Task FindDefinition_UntrustedWorkspace_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.cs", "class A { }\n");
        temp.CreateDirectory("data");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("find_definition", Args(workspaceId, "a.cs", ("offset", 6)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task FindReferences_TrustedPlainTextFile_ReturnsProviderUnavailable()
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

        var result = await client.CallToolAsync("find_references", Args(workspaceId, "notes.txt", ("offset", 0), ("includeDeclaration", true)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task FindDeclaration_TrustedPlainTextFile_ReturnsProviderUnavailable()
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

        var result = await client.CallToolAsync("find_declaration", Args(workspaceId, "notes.txt", ("offset", 0)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetTypeDefinition_MissingDocument_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");
        temp.CreateDirectory("data");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        Assert.IsTrue(engine.Trust!.Grant(WorkspaceRoot.Open(temp.PathOf("proj")).Value!).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_type_definition", Args(workspaceId, "missing.cs", ("offset", 0)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    [DataRow("find_definition")]
    [DataRow("find_declaration")]
    [DataRow("find_implementation")]
    [DataRow("get_type_definition")]
    [DataRow("find_references")]
    public async Task FindLocations_ServerTarget_ReturnsWorkspaceLocation(string tool)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        Assert.IsTrue(workspace.Documents.Open("a.demo").IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(tool, Args(workspaceId, "a.demo", ("offset", 0)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        Assert.AreEqual("a.demo", item.GetProperty("path").GetString());
        Assert.IsFalse(item.GetProperty("isExternal").GetBoolean());
        Assert.AreEqual(1, item.GetProperty("start").GetProperty("line").GetInt32());
    }

    [TestMethod]
    public async Task FindDefinition_ExternalTarget_MasksLocationUri()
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

        var result = await client.CallToolAsync("find_definition", Args(workspaceId, "a.demo", ("offset", 0)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        Assert.IsTrue(item.GetProperty("isExternal").GetBoolean());
        Assert.IsFalse(Structured(result).GetRawText().Contains("elsewhere", StringComparison.Ordinal));
        Assert.IsTrue(item.GetProperty("start").GetProperty("characterUnknown").GetBoolean());
    }

    [TestMethod]
    public async Task FindDefinition_Utf8Server_ReportsUtf16Columns()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "é😀x\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp, "demoUtf8");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        Assert.IsTrue(workspace.Documents.Open("a.demo").IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("find_definition", Args(workspaceId, "a.demo", ("offset", 3)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        // The server counts UTF-8 bytes: its "x" is at bytes 6 to 7, which is UTF-16 offsets 3 to 4 after "é😀", so 1-based columns 4 to 5.
        Assert.AreEqual(4, item.GetProperty("start").GetProperty("column").GetInt32());
        Assert.AreEqual(5, item.GetProperty("end").GetProperty("column").GetInt32());
        Assert.IsFalse(item.GetProperty("start").GetProperty("characterUnknown").GetBoolean());
    }

    [TestMethod]
    public async Task FindDefinition_TargetInOpenBuffer_ReadsUnsavedTextForPosition()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "cross-target\n");
        temp.WriteText("proj/other.demo", "zzzzzzzz\n");
        temp.CreateDirectory("data");
        WriteUserLanguage(temp, "demoUtf8");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value!;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        Assert.IsTrue(workspace.Documents.Open("a.demo").IsSuccess);
        var other = workspace.Documents.Open("other.demo").Value!.Document;
        Assert.IsTrue(other.ApplyEdits(other.Version, [new TextEdit(TextRange.FromBounds(0, 0), "é😀x\n")]).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("find_definition", Args(workspaceId, "a.demo", ("offset", 0)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var item = Structured(result).GetProperty("items")[0];
        // The target is the open, unsaved text of other.demo, not its disk copy: "x" is at UTF-16 offset 3 of line 1.
        Assert.AreEqual("other.demo", item.GetProperty("path").GetString());
        Assert.IsFalse(item.GetProperty("isExternal").GetBoolean());
        Assert.AreEqual(1, item.GetProperty("start").GetProperty("line").GetInt32());
        Assert.AreEqual(4, item.GetProperty("start").GetProperty("column").GetInt32());
        Assert.AreEqual(3, item.GetProperty("start").GetProperty("offset").GetInt32());
        Assert.AreEqual(1, item.GetProperty("length").GetInt32());
    }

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
