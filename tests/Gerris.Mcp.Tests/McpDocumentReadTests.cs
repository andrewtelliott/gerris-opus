using System.Text.Json;
using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-250: bounded range reads and the version of an open document, through MCP.</summary>
[TestClass]
public sealed class McpDocumentReadTests
{
    [TestMethod]
    public async Task ReadRange_ValidRange_ReturnsTextAndVersion()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "hello world\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "read_document_range",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("offset", 6), ("length", 5)),
            cancellationToken: cts.Token);

        var range = McpDocumentTestKit.Structured(result);
        Assert.AreEqual("world", range.GetProperty("text").GetString());
        Assert.AreEqual(1L, range.GetProperty("version").GetInt64());
    }

    [TestMethod]
    public async Task ReadRange_OffsetPastEnd_ReturnsInvalidArgumentToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "abc\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "read_document_range",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("offset", 100), ("length", 1)),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task ReadRange_RangeSplittingSurrogatePair_ReturnsInvalidArgumentToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "a\U0001F600b\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("a.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        // "a" is one unit, the emoji is two: a length of 2 from offset 0 ends inside the pair.
        var result = await client.CallToolAsync(
            "read_document_range",
            McpDocumentTestKit.Args(workspaceId, ("path", "a.txt"), ("offset", 0), ("length", 2)),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task ReadRange_RangeLargerThanOnePage_ContinuesUntilWholeRangeIsRead()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        const int length = 200_000;
        temp.WriteText("big.txt", new string('x', length));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        Assert.IsTrue(engine.Workspaces.Current!.Documents.Open("big.txt").IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var text = new StringBuilder();
        string? cursor = null;
        var pages = 0;
        do
        {
            var values = new List<(string, object?)> { ("path", "big.txt"), ("offset", 0), ("length", length) };
            if (cursor is not null)
            {
                values.Add(("cursor", cursor));
            }

            var result = await client.CallToolAsync("read_document_range", McpDocumentTestKit.Args(workspaceId, [.. values]), cancellationToken: cts.Token);
            var page = McpDocumentTestKit.Structured(result);
            text.Append(page.GetProperty("text").GetString());
            cursor = page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : page.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.IsTrue(pages > 1, "a 200000-unit range must not fit one page");
        Assert.AreEqual(length, text.Length);
    }

    [TestMethod]
    public async Task ReadRange_CursorAfterEdit_ReturnsStaleVersionToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("big.txt", new string('x', 200_000));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var open = engine.Workspaces.Current!.Documents.Open("big.txt").Value;
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
        var first = McpDocumentTestKit.Structured(await client.CallToolAsync(
            "read_document_range",
            McpDocumentTestKit.Args(workspaceId, ("path", "big.txt"), ("offset", 0), ("length", 200_000)),
            cancellationToken: cts.Token));
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.IsNotNull(cursor);
        Assert.IsTrue(open.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 0, "y")]).IsSuccess);

        var result = await client.CallToolAsync(
            "read_document_range",
            McpDocumentTestKit.Args(workspaceId, ("path", "big.txt"), ("offset", 0), ("length", 200_000), ("cursor", cursor)),
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetDocumentVersion_AfterEdit_ReturnsNewVersionInTheSharedDocument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var open = engine.Workspaces.Current!.Documents.Open("a.txt").Value;
        Assert.IsTrue(open.Document.ApplyEdits(DocumentVersion.FromValue(1), [TextEdit.Replace(0, 0, "x")]).IsSuccess);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_version", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.AreEqual(2L, McpDocumentTestKit.Structured(result).GetProperty("version").GetInt64());
    }

    [TestMethod]
    public async Task GetDocumentVersion_NotOpen_ReturnsNotFoundToolError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "one\n");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = McpDocumentTestKit.SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("get_document_version", McpDocumentTestKit.Args(workspaceId, ("path", "a.txt")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }
}
