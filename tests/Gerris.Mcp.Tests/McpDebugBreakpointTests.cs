using Gerris.Core.Results;
using Gerris.Debugging.Tests;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Gerris.Mcp.Tests.LiveDebugFixture;

namespace Gerris.Mcp.Tests;

/// <summary>G-265: the breakpoint tools edit the workspace's breakpoint store, which is the same store the UI shows, and report what a session made of them.</summary>
[TestClass]
public sealed class McpDebugBreakpointTests
{
    private const string MainPath = "src/main.c";

    [TestMethod]
    public async Task SetThenList_ReturnsTheWorkspaceBreakpointAndTheUiSeesIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var set = await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3), ("condition", "i == 2")), cancellationToken: cts.Token);
        var list = await client.CallToolAsync("list_breakpoints", Args(workspaceId), cancellationToken: cts.Token);

        Assert.IsFalse(set.IsError ?? false);
        Assert.AreEqual(MainPath, Structured(set).GetProperty("path").GetString());
        Assert.AreEqual(3, Structured(set).GetProperty("line").GetInt32());
        Assert.IsTrue(Structured(set).GetProperty("enabled").GetBoolean());
        Assert.AreEqual("i == 2", Structured(set).GetProperty("condition").GetString());
        var items = Structured(list).GetProperty("items");
        Assert.AreEqual(1, items.GetArrayLength());
        Assert.AreEqual(MainPath, items[0].GetProperty("path").GetString());
        var stored = engine.Breakpoints!.List();
        Assert.HasCount(1, stored);
        Assert.EndsWith(Path.Combine("proj", "src", "main.c"), stored[0].Path);
    }

    [TestMethod]
    public async Task SetBreakpoint_SameLineTwice_ReturnsAlreadyExists()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3)), cancellationToken: cts.Token);

        var again = await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3)), cancellationToken: cts.Token);

        Assert.IsTrue(again.IsError ?? false);
        Assert.AreEqual(ErrorCodes.AlreadyExists, McpTestHost.CodeOf(again));
        Assert.HasCount(1, engine.Breakpoints!.List());
    }

    [TestMethod]
    public async Task SetBreakpoint_MissingLine_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        Assert.IsEmpty(engine.Breakpoints!.List());
    }

    [TestMethod]
    public async Task SetBreakpoint_PathEscapingTheWorkspace_ReturnsOutsideWorkspace()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", "../outside.c"), ("line", 1)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, McpTestHost.CodeOf(result));
        Assert.IsEmpty(engine.Breakpoints!.List());
    }

    [TestMethod]
    public async Task DisableThenEnable_TogglesTheStoredBreakpoint()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3)), cancellationToken: cts.Token);

        var disabled = await client.CallToolAsync("disable_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3)), cancellationToken: cts.Token);
        Assert.IsFalse(disabled.IsError ?? false);
        Assert.IsFalse(engine.Breakpoints!.List()[0].Enabled);

        var enabled = await client.CallToolAsync("enable_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3)), cancellationToken: cts.Token);
        Assert.IsFalse(enabled.IsError ?? false);
        Assert.IsTrue(engine.Breakpoints!.List()[0].Enabled);
    }

    [TestMethod]
    public async Task RemoveBreakpoint_NoSuchBreakpoint_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("remove_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3)), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task ListBreakpoints_EntriesOverTheResponseCap_PagesAndWalksEveryBreakpoint()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var logMessage = new string('x', 16_000);
        for (var line = 1; line <= 5; line++)
        {
            engine.Breakpoints!.Add(temp.PathOf("proj/src/main.c"), line, null, null, logMessage);
        }

        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        var seen = new List<int>();
        string? cursor = null;
        do
        {
            var arguments = cursor is null ? Args(workspaceId) : Args(workspaceId, ("cursor", cursor));
            var page = await client.CallToolAsync("list_breakpoints", arguments, cancellationToken: cts.Token);
            Assert.IsFalse(page.IsError ?? false);
            seen.AddRange(Structured(page).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("line").GetInt32()));
            cursor = Structured(page).TryGetProperty("nextCursor", out var next) && next.ValueKind == System.Text.Json.JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);

        CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4, 5 }, seen);
    }

    [TestMethod]
    public async Task ClearBreakpoints_RemovesOnlyTheWorkspaceBreakpoints()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        engine.Breakpoints!.Add(temp.PathOf("proj/src/main.c"), 3, null, null, null);
        engine.Breakpoints!.Add(temp.PathOf("proj/src/main.c"), 9, null, null, null);
        engine.Breakpoints!.Add(temp.PathOf("elsewhere/other.c"), 4, null, null, null);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var cleared = await client.CallToolAsync("clear_breakpoints", Args(workspaceId), cancellationToken: cts.Token);

        Assert.IsFalse(cleared.IsError ?? false);
        Assert.AreEqual(2, Structured(cleared).GetProperty("removed").GetInt32());
        var remaining = engine.Breakpoints!.List();
        Assert.HasCount(1, remaining);
        Assert.AreEqual(temp.PathOf("elsewhere/other.c"), remaining[0].Path);
    }

    [TestMethod]
    public async Task SetBreakpointCondition_NoSuchBreakpoint_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("set_breakpoint_condition", Args(workspaceId, ("path", MainPath), ("line", 3), ("condition", "i == 2")), cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task SetBreakpoint_ConditionWithExecuteScope_StoresTheCondition()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3), ("condition", "i == 2")), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual("i == 2", Structured(result).GetProperty("condition").GetString());
    }

    [TestMethod]
    public async Task ScopeDenied_ReadOnlyProfile_EveryBreakpointWriteIsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        var target = Args(workspaceId, ("path", MainPath), ("line", 3), ("condition", "i == 2"));

        foreach (var tool in new[] { "set_breakpoint", "remove_breakpoint", "clear_breakpoints", "enable_breakpoint", "disable_breakpoint", "set_breakpoint_condition", "set_exception_breakpoints" })
        {
            var arguments = tool == "set_exception_breakpoints" ? Args(workspaceId, ("filters", Array.Empty<object>())) : target;
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false, tool);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result), tool);
        }

        Assert.IsEmpty(engine.Breakpoints!.List());
    }

    [TestMethod]
    public async Task GetBreakpointStatus_ConditionTheAdapterCannotHonor_ReportsUnsupportedAndVerifiedLinesReportVerified()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"}]}");
        var adapter = new FakeDebugAdapter();
        using var engine = LiveEngine(temp, [], adapter);
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value;
        engine.Trust!.Grant(workspace.Root);
        var starting = engine.Debugging.StartAsync(Configuration(engine, "run"), engine.Breakpoints!, cts.Token);
        await PlayStartAsync(adapter, ConfigurationDone);
        var sessionId = (await starting).Value.Id;
        var session = engine.Debugging.Get(sessionId).Value.Session;
        await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        const string verifiedLine3 = """{"breakpoints":[{"id":1,"verified":true,"line":3}]}""";
        // The pump sends one setBreakpoints at a time for each store change: answer the first before the conditional
        // breakpoint is added, so the second request is the one that carries the new state and is answered too.
        await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 3)), cancellationToken: cts.Token);
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), verifiedLine3);
        await client.CallToolAsync("set_breakpoint", Args(workspaceId, ("path", MainPath), ("line", 9), ("condition", "i == 2")), cancellationToken: cts.Token);
        await adapter.RespondAsync(await adapter.ReceiveAsync("setBreakpoints"), verifiedLine3);
        await session.WaitForBreakpointSyncAsync(cts.Token);

        var result = await client.CallToolAsync("get_breakpoint_status", Args(workspaceId, ("sessionId", sessionId)), cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var items = Structured(result).GetProperty("items");
        Assert.AreEqual(2, items.GetArrayLength());
        Assert.AreEqual(3, items[0].GetProperty("line").GetInt32());
        Assert.IsTrue(items[0].GetProperty("verified").GetBoolean());
        Assert.AreEqual(9, items[1].GetProperty("line").GetInt32());
        Assert.IsFalse(items[1].GetProperty("verified").GetBoolean());
        Assert.AreEqual(ErrorCodes.Unsupported, items[1].GetProperty("errorCode").GetString());
    }

    private static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, McpProfile profile, CancellationToken cancellationToken)
    {
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), profile));
        return await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cancellationToken);
    }

    private static Dictionary<string, object?> Args(string workspaceId, params (string Key, object? Value)[] extra)
    {
        var arguments = new Dictionary<string, object?> { ["workspaceId"] = workspaceId };
        foreach (var (key, value) in extra)
        {
            arguments[key] = value;
        }

        return arguments;
    }
}
