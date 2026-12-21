using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-256 and G-257: the syntax tree, node, query, error, comment, token and language tools work through the official MCP
/// client, over the same parse the UI highlights, with stable error codes, paging and stale node ids rejected.
/// </summary>
[TestClass]
public sealed class McpSyntaxToolsTests
{
    private const string Method = "class A\n{\n    void M() { int x = 1; }\n}\n";

    [TestMethod]
    public async Task GetSyntaxTree_CSharpFile_ReturnsRootAtDocumentVersion()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_syntax_tree", Args(workspaceId, "a.cs"), cancellationToken: cts.Token);

        var tree = Structured(result);
        Assert.AreEqual(1, tree.GetProperty("version").GetInt64());
        Assert.AreEqual("compilation_unit", tree.GetProperty("root").GetProperty("type").GetString());
        Assert.AreEqual(0, tree.GetProperty("root").GetProperty("start").GetInt32());
        Assert.AreEqual(Method.Length, tree.GetProperty("root").GetProperty("length").GetInt32());
    }

    [TestMethod]
    public async Task GetSyntaxTree_ChildrenPaged_ReturnsNextOffsetUntilLastPage()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", "class A {}\nclass B {}\nclass C {}\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var first = Structured(await client.CallToolAsync("get_syntax_tree", Args(workspaceId, "a.cs", ("limit", 1)), cancellationToken: cts.Token));
        Assert.AreEqual(3, first.GetProperty("total").GetInt32());
        Assert.AreEqual(1, first.GetProperty("children").GetArrayLength());
        Assert.AreEqual(1, first.GetProperty("nextOffset").GetInt32());

        var last = Structured(await client.CallToolAsync("get_syntax_tree", Args(workspaceId, "a.cs", ("offset", 2), ("limit", 1)), cancellationToken: cts.Token));
        Assert.AreEqual(1, last.GetProperty("children").GetArrayLength());
        Assert.AreEqual(JsonValueKind.Null, last.GetProperty("nextOffset").ValueKind);
    }

    [TestMethod]
    public async Task GetSyntaxNode_NodeIdAfterEdit_ReturnsStaleVersionAndTreeMatchesLiveBuffer()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        var oldRootId = Structured(await client.CallToolAsync("get_syntax_tree", Args(workspaceId, "a.cs"), cancellationToken: cts.Token))
            .GetProperty("root").GetProperty("id").GetString()!;

        var applied = await client.CallToolAsync(
            "apply_edits",
            new Dictionary<string, object?>
            {
                ["workspaceId"] = workspaceId,
                ["path"] = "a.cs",
                ["expectedVersion"] = 1,
                ["edits"] = new[] { new Dictionary<string, object?> { ["offset"] = 0, ["length"] = 0, ["text"] = "// header\n" } },
            },
            cancellationToken: cts.Token);
        Assert.IsFalse(applied.IsError ?? false);

        var stale = await client.CallToolAsync("get_syntax_node", Args(workspaceId, "a.cs", ("nodeId", oldRootId)), cancellationToken: cts.Token);
        Assert.IsTrue(stale.IsError);
        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(stale));

        var tree = Structured(await client.CallToolAsync("get_syntax_tree", Args(workspaceId, "a.cs"), cancellationToken: cts.Token));
        Assert.AreEqual(2, tree.GetProperty("version").GetInt64());
        var document = engine.Workspaces.Current!.Documents.Find("a.cs")!.Document;
        Assert.AreEqual(document.Snapshot.Length, tree.GetProperty("root").GetProperty("length").GetInt32());
    }

    [TestMethod]
    public async Task GetEnclosingNode_CaretInsideMethodBody_ReturnsSmallestCoveringNode()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        var caret = Method.IndexOf('x');

        var result = await client.CallToolAsync("get_enclosing_node", Args(workspaceId, "a.cs", ("offset", caret)), cancellationToken: cts.Token);

        var node = Structured(result).GetProperty("node");
        var start = node.GetProperty("start").GetInt32();
        Assert.AreNotEqual("compilation_unit", node.GetProperty("type").GetString());
        Assert.IsTrue(start <= caret && caret < start + node.GetProperty("length").GetInt32());
    }

    [TestMethod]
    public async Task GetParentNode_FirstChildOfRoot_ReturnsRoot()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        var tree = Structured(await client.CallToolAsync("get_syntax_tree", Args(workspaceId, "a.cs"), cancellationToken: cts.Token));
        var rootId = tree.GetProperty("root").GetProperty("id").GetString()!;
        var childId = tree.GetProperty("children")[0].GetProperty("id").GetString()!;

        var parent = Structured(await client.CallToolAsync("get_parent_node", Args(workspaceId, "a.cs", ("nodeId", childId)), cancellationToken: cts.Token));

        Assert.AreEqual(rootId, parent.GetProperty("parent").GetProperty("id").GetString());
    }

    [TestMethod]
    public async Task QuerySyntaxTree_MethodNameQuery_ReturnsCaptureAtName()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "query_syntax_tree",
            Args(workspaceId, "a.cs", ("query", "(method_declaration name: (identifier) @name)")),
            cancellationToken: cts.Token);

        var page = Structured(result);
        var capture = page.GetProperty("captures");
        Assert.AreEqual(1, capture.GetArrayLength());
        Assert.AreEqual("name", capture[0].GetProperty("name").GetString());
        Assert.AreEqual(Method.IndexOf('M'), capture[0].GetProperty("start").GetInt32());
        Assert.AreEqual(1, capture[0].GetProperty("length").GetInt32());
        Assert.IsFalse(page.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task QuerySyntaxTree_MaxCapturesOne_ReturnsTruncatedPage()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "query_syntax_tree",
            Args(workspaceId, "a.cs", ("query", "(identifier) @id"), ("maxCaptures", 1)),
            cancellationToken: cts.Token);

        var page = Structured(result);
        Assert.AreEqual(1, page.GetProperty("captures").GetArrayLength());
        Assert.IsTrue(page.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task QuerySyntaxTree_MalformedQuery_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "query_syntax_tree",
            Args(workspaceId, "a.cs", ("query", "(method_declaration")),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task QuerySyntaxTree_QueryOverLimit_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "query_syntax_tree",
            Args(workspaceId, "a.cs", ("query", new string('a', 4097))),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetSyntaxErrors_MissingCloseBrace_ReturnsErrorOrMissingFinding()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", "class A\n{\n    void M() { int x = 1;\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_syntax_errors", Args(workspaceId, "a.cs"), cancellationToken: cts.Token);

        var items = Structured(result).GetProperty("items");
        Assert.IsTrue(items.GetArrayLength() > 0);
        foreach (var item in items.EnumerateArray())
        {
            var kind = item.GetProperty("kind").GetString();
            Assert.IsTrue(kind is "error" or "missing", $"Unexpected kind {kind}.");
        }
    }

    [TestMethod]
    public async Task GetComments_LineComment_ReturnsCommentFindingOnly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", "// hi\nclass A {}\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_comments", Args(workspaceId, "a.cs"), cancellationToken: cts.Token);

        var items = Structured(result).GetProperty("items");
        Assert.AreEqual(1, items.GetArrayLength());
        Assert.AreEqual("comment", items[0].GetProperty("kind").GetString());
        Assert.AreEqual(0, items[0].GetProperty("start").GetInt32());
        Assert.AreEqual(5, items[0].GetProperty("length").GetInt32());
    }

    [TestMethod]
    public async Task GetSyntaxTokens_StartWithoutLength_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_syntax_tokens", Args(workspaceId, "a.cs", ("start", 0)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetSyntaxTree_FileWithoutGrammar_ReturnsUnsupported()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("notes.txt", "plain text");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_syntax_tree", Args(workspaceId, "notes.txt"), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.Unsupported, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetSyntaxTokens_WholeDocument_ReturnsTokensInsideTheText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", Method);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_syntax_tokens", Args(workspaceId, "a.cs"), cancellationToken: cts.Token);

        var items = Structured(result).GetProperty("items");
        Assert.IsTrue(items.GetArrayLength() > 0);
        foreach (var item in items.EnumerateArray())
        {
            var start = item.GetProperty("start").GetInt32();
            Assert.IsTrue(start >= 0 && start + item.GetProperty("length").GetInt32() <= Method.Length);
        }
    }

    [TestMethod]
    public async Task GetSupportedLanguages_Listing_IncludesCSharpWithGrammarAvailable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("get_supported_languages", new Dictionary<string, object?>(), cancellationToken: cts.Token);

        var languages = Structured(result).GetProperty("languages");
        Assert.IsTrue(languages.EnumerateArray().Any(language =>
            language.GetProperty("grammar").GetString() == "c-sharp" && language.GetProperty("grammarAvailable").GetBoolean()));
    }

    [TestMethod]
    public async Task GetSyntaxTree_PathEscapingWorkspace_ReturnsOutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_syntax_tree", Args(workspaceId, "../escape.cs"), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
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
