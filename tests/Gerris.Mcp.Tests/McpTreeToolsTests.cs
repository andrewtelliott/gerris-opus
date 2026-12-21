using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-246: get_workspace_tree, list_files and get_file_info page, exclude and confine paths to the workspace.</summary>
[TestClass]
public sealed class McpTreeToolsTests
{
    [TestMethod]
    public async Task ListFiles_WalkingCursorPages_ReturnsEveryEntryOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        for (var i = 1; i <= 5; i++)
        {
            temp.WriteText($"f{i}.txt", "x");
        }

        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var names = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var args = new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["limit"] = 2 };
            if (cursor is not null)
            {
                args["cursor"] = cursor;
            }

            var page = Structured(await client.CallToolAsync("list_files", args, cancellationToken: cts.Token));
            names.AddRange(page.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("path").GetString()!));
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            pages++;
        }
        while (cursor is not null);

        Assert.AreEqual(3, pages);
        CollectionAssert.AreEqual(new[] { "f1.txt", "f2.txt", "f3.txt", "f4.txt", "f5.txt" }, names);
    }

    [TestMethod]
    public async Task ListFiles_LongNamesOverPageBudget_PagesStayUnderCapAndLoseNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var expected = new List<string>();
        for (var i = 0; i < 200; i++)
        {
            var name = $"f{i:000}" + new string('x', 236);
            temp.WriteText(name, "x");
            expected.Add(name);
        }

        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var names = new List<string>();
        string? cursor = null;
        var firstPageCount = -1;
        do
        {
            var args = new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["limit"] = 200 };
            if (cursor is not null)
            {
                args["cursor"] = cursor;
            }

            var page = Structured(await client.CallToolAsync("list_files", args, cancellationToken: cts.Token));
            var pagePaths = Paths(page);
            firstPageCount = firstPageCount < 0 ? pagePaths.Length : firstPageCount;
            names.AddRange(pagePaths);
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);

        Assert.IsLessThan(200, firstPageCount, "A page of long names must be cut by the byte budget.");
        CollectionAssert.AreEqual(expected, names);
    }

    [TestMethod]
    public async Task GetWorkspaceTree_ExcludedDirectory_IsNotListedAndDepthLimitsDescent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("keep/deep/inner.txt", "d");
        temp.WriteText("skip/hidden.txt", "h");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, ["skip/"], watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var tree = Structured(await client.CallToolAsync(
            "get_workspace_tree",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["maxDepth"] = 1 },
            cancellationToken: cts.Token));

        CollectionAssert.AreEqual(new[] { "keep" }, Paths(tree));
    }

    [TestMethod]
    public async Task ListFiles_LimitOutOfRange_InvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        foreach (var limit in new[] { 0, 201 })
        {
            var result = await client.CallToolAsync(
                "list_files",
                new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["limit"] = limit },
                cancellationToken: cts.Token);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task ListFiles_PathEscapingTheWorkspace_OutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "list_files",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "../.." },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetFileInfo_FileAndDirectory_ReportsKindAndLength()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("dir/a.txt", "hello");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var file = Structured(await client.CallToolAsync(
            "get_file_info",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "dir/a.txt" },
            cancellationToken: cts.Token));
        var directory = Structured(await client.CallToolAsync(
            "get_file_info",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "dir" },
            cancellationToken: cts.Token));

        Assert.AreEqual("file", file.GetProperty("kind").GetString());
        Assert.AreEqual(5L, file.GetProperty("length").GetInt64());
        Assert.AreEqual("directory", directory.GetProperty("kind").GetString());
    }

    [TestMethod]
    public async Task GetFileInfo_MissingOrEscapingPath_NotFoundOrOutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var missing = await client.CallToolAsync(
            "get_file_info",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "nope.txt" },
            cancellationToken: cts.Token);
        var escaping = await client.CallToolAsync(
            "get_file_info",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["path"] = "../outside.txt" },
            cancellationToken: cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(missing));
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(escaping));
    }

    private static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken cancellationToken) =>
        Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken))
            .GetProperty("workspaceId").GetString()!;

    private static string[] Paths(JsonElement page) =>
        page.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("path").GetString()!).ToArray();

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
