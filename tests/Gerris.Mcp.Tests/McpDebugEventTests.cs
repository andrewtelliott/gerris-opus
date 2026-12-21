using System.Text.Json;
using Gerris.Debugging;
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

    /// <summary>Waits, in bounded rounds, for a Stopped event after the cursor; a round may return earlier transitions first.</summary>
    private static async Task<JsonElement> WaitForStopAsync(McpClient client, string workspaceId, long afterSequence, CancellationToken token)
    {
        for (var round = 0; round < 10; round++)
        {
            var batch = Structured(await client.CallToolAsync("wait_for_debug_event", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["afterSequence"] = afterSequence, ["timeoutMs"] = 5000 }, cancellationToken: token));
            foreach (var item in batch.GetProperty("events").EnumerateArray())
            {
                if (item.GetProperty("state").GetString() == "Stopped")
                {
                    return item;
                }
            }

            afterSequence = batch.GetProperty("nextCursor").GetInt64();
        }

        Assert.Fail("No Stopped event arrived within the bounded rounds.");
        return default;
    }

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

        await adapter.EventAsync("stopped", StoppedBody);
        var stop = await WaitForStopAsync(client, workspaceId, 0, cts.Token);

        Assert.AreEqual(sessionId, stop.GetProperty("sessionId").GetString());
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
        await WaitForStopAsync(client, workspaceId, 0, cts.Token);

        var result = await client.CallToolAsync("get_debug_output", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId }, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var entries = Structured(result).GetProperty("entries");
        Assert.AreEqual(1, entries.GetArrayLength());
        Assert.AreEqual("hello from the debuggee\n", entries[0].GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task WaitForDebugEvent_StopAfterAnEarlierRead_IsDeliveredFromTheCursor()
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
        var earlier = await client.CallToolAsync("wait_for_debug_event", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["afterSequence"] = 0, ["timeoutMs"] = 5000 }, cancellationToken: cts.Token);
        var cursor = Structured(earlier).GetProperty("nextCursor").GetInt64();

        await adapter.EventAsync("stopped", StoppedBody);
        var stop = await WaitForStopAsync(client, workspaceId, cursor, cts.Token);
        Assert.AreEqual(sessionId, stop.GetProperty("sessionId").GetString());
    }

    [TestMethod]
    public async Task WaitForDebugEvent_NoEventWithinTimeout_ReturnsTimedOut()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("wait_for_debug_event", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["timeoutMs"] = 50 }, cancellationToken: cts.Token);

        Assert.AreEqual(0, Structured(result).GetProperty("events").GetArrayLength());
        Assert.IsTrue(Structured(result).GetProperty("timedOut").GetBoolean());
    }

    [TestMethod]
    public async Task WaitForDebugEvent_ClientCancelsTheWait_CallEndsCancelled()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var waiting = client.CallToolAsync("wait_for_debug_event", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["timeoutMs"] = 60000 }, cancellationToken: waitCts.Token);
        waitCts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await waiting);
    }

    [TestMethod]
    public async Task WaitForDebugEvent_MoreEventsThanCapacity_ReportsTheLostMarker()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        for (var i = 0; i < DebugSessionManager.EventCapacity + 10; i++)
        {
            engine.Debugging.Events.Publish(new DebugEvent("session-1", DebugSessionState.Running, DebugSessionTrigger.Resumed));
        }

        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("wait_for_debug_event", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["afterSequence"] = 0, ["maxCount"] = 10 }, cancellationToken: cts.Token);

        var batch = Structured(result);
        Assert.IsTrue(batch.GetProperty("lost").GetBoolean());
        Assert.AreEqual(batch.GetProperty("oldestRetained").GetInt64(), batch.GetProperty("events")[0].GetProperty("sequence").GetInt64());
    }

    [TestMethod]
    public async Task GetEvents_MoreEventsThanCapacity_ReportsTheLostMarker()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        Directory.CreateDirectory(temp.PathOf("proj"));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, EventCapacity: 8));
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        for (var i = 0; i < 20; i++)
        {
            engine.Events.Publish(new EngineEvent("tick"));
        }

        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("get_events", new Dictionary<string, object?> { ["afterSequence"] = 0 }, cancellationToken: cts.Token);

        Assert.IsTrue(Structured(result).GetProperty("lost").GetBoolean());
    }

    [TestMethod]
    public async Task GetDebugOutput_MoreEntriesThanTheCap_PagesFromTheCursorAndCountsTheMissed()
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
        var output = engine.Debugging.Get(sessionId).Value.Session.Output;
        for (var i = 0; i < DebugOutputBuffer.DefaultMaxEntries + 10; i++)
        {
            output.Append(DebugOutputCategory.Console, $"line {i}\n");
        }

        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.Debug));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var first = Structured(await client.CallToolAsync("get_debug_output", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId, ["afterSequence"] = 0, ["maxEntries"] = 100 }, cancellationToken: cts.Token));
        var entries = first.GetProperty("entries");
        Assert.AreEqual(100, entries.GetArrayLength());
        Assert.IsTrue(first.GetProperty("truncated").GetBoolean());
        Assert.IsTrue(first.GetProperty("missedEntries").GetInt64() > 0);

        var second = Structured(await client.CallToolAsync("get_debug_output", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId, ["afterSequence"] = first.GetProperty("nextCursor").GetInt64(), ["maxEntries"] = 100 }, cancellationToken: cts.Token));
        Assert.AreEqual(entries[99].GetProperty("sequence").GetInt64() + 1, second.GetProperty("entries")[0].GetProperty("sequence").GetInt64());
        Assert.IsFalse(second.GetProperty("truncated").GetBoolean());
    }
}
