using Gerris.Debugging.Tests;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using static Gerris.Mcp.Tests.LiveDebugFixture;

namespace Gerris.Mcp.Tests;

/// <summary>G-264: the debug event and output tools read the session stream and output history after a caller's cursor.</summary>
[TestClass]
public sealed class McpDebugEventTests
{
    private const string StoppedBody = """{"reason":"breakpoint","threadId":1,"allThreadsStopped":true}""";

    [TestMethod]
    public async Task WaitForDebugEvent_StopAlreadyRecorded_ReturnsTheStopFromTheCursor()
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
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("wait_for_debug_event", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["afterSequence"] = 0, ["timeoutMs"] = 5000 }, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var events = Structured(result).GetProperty("events");
        var stop = events.EnumerateArray().Single(item => item.GetProperty("state").GetString() == "Stopped");
        Assert.AreEqual(sessionId, stop.GetProperty("sessionId").GetString());
        Assert.IsFalse(Structured(result).GetProperty("timedOut").GetBoolean());
    }

    [TestMethod]
    public async Task WaitForDebugEvent_NoEventsAndZeroTimeout_ReturnsTimedOutWithoutWaiting()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("wait_for_debug_event", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["timeoutMs"] = 0 }, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(0, Structured(result).GetProperty("events").GetArrayLength());
        Assert.IsTrue(Structured(result).GetProperty("timedOut").GetBoolean());
    }

    [TestMethod]
    public async Task GetDebugOutput_SessionWithOutput_ReturnsTheEntriesOfTheNamedSession()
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
        await adapter.EventAsync("output", """{"category":"stdout","output":"hello from the debuggee\n"}""");
        await adapter.EventAsync("stopped", StoppedBody);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        // The stop is recorded after the output that preceded it, so waiting for it orders the read below.
        await client.CallToolAsync("wait_for_debug_event", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["timeoutMs"] = 5000 }, cancellationToken: cts.Token);

        var result = await client.CallToolAsync("get_debug_output", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId }, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var entries = Structured(result).GetProperty("entries");
        Assert.AreEqual(1, entries.GetArrayLength());
        Assert.AreEqual("hello from the debuggee\n", entries[0].GetProperty("text").GetString());
    }
}
