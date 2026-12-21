using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-241 and G-235: get_workspace, read_document and apply_edits work through the official MCP client, over the same
/// open document the desktop UI edits.
/// </summary>
[TestClass]
public sealed class McpDocumentToolsTests
{
    [TestMethod]
    public async Task Round_Trip_ReadThenApplyEdits_UpdatesTheSharedOpenDocument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\ntwo\nthree\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token);
        var workspaceId = Structured(workspace).GetProperty("workspaceId").GetString()!;

        var page = await client.CallToolAsync(
            "read_document",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt", ["maxLines"] = 2 },
            cancellationToken: cts.Token);
        var read = Structured(page);
        Assert.AreEqual("one\ntwo\n", read.GetProperty("text").GetString());
        Assert.IsTrue(read.GetProperty("hasMore").GetBoolean());
        var version = read.GetProperty("version").GetInt64();

        var applied = await client.CallToolAsync(
            "apply_edits",
            new Dictionary<string, object?>
            {
                ["workspaceId"] = workspaceId,
                ["path"] = "a.txt",
                ["expectedVersion"] = version,
                ["edits"] = new[] { new Dictionary<string, object?> { ["offset"] = 4, ["length"] = 3, ["text"] = "TWO" } },
            },
            cancellationToken: cts.Token);
        Assert.IsFalse(applied.IsError ?? false);
        Assert.AreEqual(version + 1, Structured(applied).GetProperty("version").GetInt64());

        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual("one\nTWO\nthree\n", document.Snapshot.GetText(0, document.Snapshot.Length));
    }

    [TestMethod]
    public async Task ApplyEdits_StaleExpectedVersion_ReturnsStaleVersionToolErrorAndLeavesDocumentUnchanged()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token))
            .GetProperty("workspaceId").GetString()!;

        var stale = await client.CallToolAsync(
            "apply_edits",
            new Dictionary<string, object?>
            {
                ["workspaceId"] = workspaceId,
                ["path"] = "a.txt",
                ["expectedVersion"] = 7,
                ["edits"] = Array.Empty<object>(),
            },
            cancellationToken: cts.Token);

        Assert.IsTrue(stale.IsError);
        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(stale));
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual(1, document.Version.Value);
    }

    [TestMethod]
    public async Task ReadDocument_StartLinePastEnd_ReturnsInvalidArgumentToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token))
            .GetProperty("workspaceId").GetString()!;

        var result = await client.CallToolAsync(
            "read_document",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt", ["startLine"] = 99 },
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task ApplyEdits_NullEditElement_ReturnsInvalidArgumentAndLeavesDocumentUnchanged()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token))
            .GetProperty("workspaceId").GetString()!;

        var result = await client.CallToolAsync(
            "apply_edits",
            new Dictionary<string, object?>
            {
                ["workspaceId"] = workspaceId,
                ["path"] = "a.txt",
                ["expectedVersion"] = 1,
                ["edits"] = new object?[] { null },
            },
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        var document = engine.Workspaces.Current!.Documents.Find("a.txt")!.Document;
        Assert.AreEqual(1, document.Version.Value);
    }

    [TestMethod]
    public async Task ReadDocument_UnknownMember_ReturnsInvalidArgumentToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cts.Token))
            .GetProperty("workspaceId").GetString()!;

        var result = await client.CallToolAsync(
            "read_document",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "a.txt", ["bogus"] = 1 },
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
