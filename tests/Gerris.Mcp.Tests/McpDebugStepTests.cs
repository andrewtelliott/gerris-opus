using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Gerris.Mcp.Tests.LiveDebugFixture;

namespace Gerris.Mcp.Tests;

/// <summary>G-263: the debug control tools list threads, pause, continue and step on the session the caller names or the UI shows.</summary>
[TestClass]
public sealed class McpDebugStepTests
{
    private const string StoppedBody = """{"reason":"breakpoint","threadId":1,"allThreadsStopped":true}""";

    [TestMethod]
    public async Task ListDebugThreads_StoppedSession_ReturnsThreadsAndMarksTheSelectedOne()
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
        await adapter.EventAsync("stopped", StoppedBody);
        await UntilStoppedAsync(engine, cts.Token);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var listing = client.CallToolAsync("list_debug_threads", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId }, cancellationToken: cts.Token);
        var threads = await adapter.ReceiveAsync("threads");
        await adapter.RespondAsync(threads, """{"threads":[{"id":1,"name":"main"},{"id":2,"name":"worker"}]}""");
        var result = await listing;

        Assert.IsFalse(result.IsError ?? false);
        var items = Structured(result).GetProperty("items");
        Assert.AreEqual(2, items.GetArrayLength());
        Assert.AreEqual("main", items[0].GetProperty("name").GetString());
        Assert.IsTrue(items[0].GetProperty("selected").GetBoolean());
        Assert.IsFalse(items[1].GetProperty("selected").GetBoolean());
    }

    [TestMethod]
    public async Task Pause_NoSessionNamedAndNoneSelected_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("pause_execution", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }, cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task Continue_RunningSession_RejectedWithoutContactingTheAdapter()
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
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "continue_execution",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId },
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.InvalidState, McpTestHost.CodeOf(result));
        Assert.AreEqual(0, adapter.ReceivedCommands.Count(command => command == "continue"));
    }

    [TestMethod]
    public async Task StepInto_StoppedSession_SendsStepInForTheNamedThread()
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
        await adapter.EventAsync("stopped", StoppedBody);
        await UntilStoppedAsync(engine, cts.Token);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var stepping = client.CallToolAsync(
            "step_into",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId, ["threadId"] = 1 },
            cancellationToken: cts.Token);
        var request = await adapter.ReceiveAsync("stepIn");
        await adapter.RespondAsync(request);
        var result = await stepping;

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(1, Structured(result).GetProperty("threadId").GetInt32());
    }

    [TestMethod]
    public async Task StepOver_StoppedSession_AcceptsTheActiveSessionWithoutAnId()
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
        Assert.IsTrue((await starting).IsSuccess);
        await adapter.EventAsync("stopped", StoppedBody);
        await UntilStoppedAsync(engine, cts.Token);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var stepping = client.CallToolAsync("step_over", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }, cancellationToken: cts.Token);
        await adapter.RespondAsync(await adapter.ReceiveAsync("next"));
        var result = await stepping;

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(1, Structured(result).GetProperty("threadId").GetInt32());
    }

    /// <summary>Waits until the session has processed the adapter's stop; a step sent before that is refused.</summary>
    private static async Task UntilStoppedAsync(GerrisEngine engine, CancellationToken cancellationToken)
    {
        while (engine.Debugging.Active?.Session.State != DebugSessionState.Stopped)
        {
            await Task.Delay(5, cancellationToken);
        }
    }
}
