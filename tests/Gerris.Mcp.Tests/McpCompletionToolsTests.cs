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
/// G-258: completions, hover and signature help go through the engine's language sessions. The success path needs a
/// running server and is covered by the language tests; here the trust check, the missing server and the missing
/// document answer with their stable error codes over the official MCP client.
/// </summary>
[TestClass]
public sealed class McpCompletionToolsTests
{
    [TestMethod]
    public async Task GetCompletions_UntrustedWorkspace_ReturnsPermissionDenied()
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

        var result = await client.CallToolAsync("get_completions", Args(workspaceId, "a.cs", ("position", 6)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetHoverInformation_TrustedPlainTextFile_ReturnsProviderUnavailable()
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

        var result = await client.CallToolAsync("get_hover_information", Args(workspaceId, "notes.txt", ("position", 0)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetSignatureHelp_MissingDocument_ReturnsNotFound()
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

        var result = await client.CallToolAsync("get_signature_help", Args(workspaceId, "missing.cs", ("position", 0)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetHoverInformation_UnsavedEdit_ServerReceivesUnsavedText()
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
        Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "unsaved-marker ")]).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_hover_information", Args(workspaceId, "a.demo", ("position", 0)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        Assert.IsTrue(Structured(result).GetProperty("text").GetString()!.Contains("unsaved-marker let x", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GetCompletions_ServerItems_ReturnsLabelsAtVersion()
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
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_completions", Args(workspaceId, "a.demo", ("position", 3)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        var structured = Structured(result);
        Assert.AreEqual(document.Version.Value, structured.GetProperty("version").GetInt64());
        Assert.IsTrue(structured.GetProperty("items").EnumerateArray().Any(item => item.GetProperty("label").GetString() == "demoItem"));
    }

    [TestMethod]
    public async Task GetSignatureHelp_UnsavedEdit_ServerSignatureContainsUnsavedText()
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
        Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "unsaved-marker ")]).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_signature_help", Args(workspaceId, "a.demo", ("position", 0)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError == true);
        Assert.AreEqual("unsaved-marker let x\n", Structured(result).GetProperty("label").GetString());
    }

    private static void WriteUserLanguage(TempWorkspace temp)
    {
        var server = $", \"languageServer\": {{ \"command\": {JsonSerializer.Serialize(FakeProcess.ExecutablePath)}, \"args\": [\"lsp:demoItem\"] }}";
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
