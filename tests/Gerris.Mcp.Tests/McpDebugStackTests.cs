using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Gerris.Mcp.Tests.LiveDebugFixture;

namespace Gerris.Mcp.Tests;

/// <summary>G-266: the stack rows read the call stack, one frame and a frame's scopes of a stopped thread. A frame or scope from an earlier stop is stale and is refused.</summary>
[TestClass]
public sealed class McpDebugStackTests
{
    private const string StoppedBody = """{"reason":"breakpoint","threadId":1,"allThreadsStopped":true}""";

    [TestMethod]
    public async Task CallStack_StoppedThread_ReturnsFramesWithWorkspacePathsAndTheUiSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_call_stack", Args(workspaceId), cancellationToken: cts.Token);
            var request = await adapter.ReceiveAsync("stackTrace");
            await adapter.RespondAsync(request, Frames(temp.PathOf("proj/src/main.c")));
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            var items = Structured(result).GetProperty("items");
            Assert.AreEqual(3, items.GetArrayLength());
            Assert.AreEqual("main", items[0].GetProperty("name").GetString());
            Assert.AreEqual("src/main.c", items[0].GetProperty("path").GetString());
            Assert.AreEqual(3, items[0].GetProperty("line").GetInt32());
            Assert.AreEqual(stop.StopGeneration, items[0].GetProperty("stopGeneration").GetInt64());
            Assert.AreEqual("/elsewhere/lib.c", items[1].GetProperty("path").GetString());
            Assert.AreEqual(JsonValueKind.Null, items[2].GetProperty("path").ValueKind);
            Assert.AreEqual(JsonValueKind.Null, items[2].GetProperty("line").ValueKind);
        }
    }

    [TestMethod]
    public async Task CallStack_StackOverTheResponseCap_PagesAndWalksEveryFrame()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, sessionId) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);
            var big = JsonSerializer.Serialize(new
            {
                stackFrames = Enumerable.Range(0, 5).Select(i => new { id = 20 + i, name = new string('f', 20_000), line = 1, column = 1 }),
            });

            var ids = new List<int>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var arguments = Args(workspaceId, ("sessionId", sessionId), ("threadId", 1));
                if (cursor is not null)
                {
                    arguments["cursor"] = cursor;
                }

                var call = client.CallToolAsync("get_call_stack", arguments, cancellationToken: cts.Token);
                var request = await adapter.ReceiveAsync("stackTrace");
                await adapter.RespondAsync(request, big);
                var page = await call;
                Assert.IsFalse(page.IsError ?? false);
                ids.AddRange(Structured(page).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("frameId").GetInt32()));
                cursor = Structured(page).TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
                pages++;
            }
            while (cursor is not null);

            Assert.IsGreaterThan(1, pages);
            CollectionAssert.AreEqual(new[] { 20, 21, 22, 23, 24 }, ids);
        }
    }

    [TestMethod]
    public async Task CallStack_NoSelectedThreadAndNoThreadNamed_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _, _, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_call_stack", Args(workspaceId), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task GetStackFrame_CurrentStop_ReturnsTheNamedFrame()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, sessionId) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_stack_frame", Args(workspaceId, ("sessionId", sessionId), ("threadId", 1), ("frameId", 11), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);
            var request = await adapter.ReceiveAsync("stackTrace");
            await adapter.RespondAsync(request, Frames(temp.PathOf("proj/src/main.c")));
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual("lib", Structured(result).GetProperty("name").GetString());
            Assert.AreEqual(7, Structured(result).GetProperty("line").GetInt32());
        }
    }

    [TestMethod]
    public async Task GetStackFrame_FrameFromEarlierStop_ReturnsStaleVersionWithoutAnswering()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, sessionId) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var first = await StopAsync(adapter, session, 0, cts.Token);
            await adapter.EventAsync("continued", """{"threadId":1,"allThreadsContinued":true}""");
            await StopAsync(adapter, session, first.Sequence, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_stack_frame", Args(workspaceId, ("sessionId", sessionId), ("threadId", 1), ("frameId", 11), ("stopGeneration", first.StopGeneration)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task GetStackFrame_NoSuchFrame_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, sessionId) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_stack_frame", Args(workspaceId, ("sessionId", sessionId), ("threadId", 1), ("frameId", 99), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);
            var request = await adapter.ReceiveAsync("stackTrace");
            await adapter.RespondAsync(request, Frames(temp.PathOf("proj/src/main.c")));
            var result = await call;

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task GetScopes_CurrentStop_ReturnsTheScopesWithTheirVariablesReferences()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, sessionId) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_scopes", Args(workspaceId, ("sessionId", sessionId), ("threadId", 1), ("frameId", 10), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);
            var request = await adapter.ReceiveAsync("scopes");
            await adapter.RespondAsync(request, """{"scopes":[{"name":"Locals","variablesReference":5,"expensive":false,"presentationHint":"locals"},{"name":"Globals","variablesReference":6,"expensive":true}]}""");
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            var items = Structured(result).GetProperty("items");
            Assert.AreEqual(2, items.GetArrayLength());
            Assert.AreEqual("Locals", items[0].GetProperty("name").GetString());
            Assert.AreEqual(5, items[0].GetProperty("variablesReference").GetInt32());
            Assert.AreEqual("locals", items[0].GetProperty("presentationHint").GetString());
            Assert.IsTrue(items[1].GetProperty("expensive").GetBoolean());
            Assert.AreEqual(stop.StopGeneration, items[1].GetProperty("stopGeneration").GetInt64());
        }
    }

    [TestMethod]
    public async Task GetScopes_FrameFromEarlierStop_ReturnsStaleVersionWithoutAnswering()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, sessionId) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var first = await StopAsync(adapter, session, 0, cts.Token);
            await adapter.EventAsync("continued", """{"threadId":1,"allThreadsContinued":true}""");
            await StopAsync(adapter, session, first.Sequence, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_scopes", Args(workspaceId, ("sessionId", sessionId), ("threadId", 1), ("frameId", 10), ("stopGeneration", first.StopGeneration)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.StaleVersion, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task GetScopes_MissingFrameId_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, sessionId) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            var stop = await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("get_scopes", Args(workspaceId, ("sessionId", sessionId), ("threadId", 1), ("stopGeneration", stop.StopGeneration)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task StackRows_ReadOnlyProfile_ReadTheStack()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_call_stack", Args(workspaceId), cancellationToken: cts.Token);
            var request = await adapter.ReceiveAsync("stackTrace");
            await adapter.RespondAsync(request, Frames(temp.PathOf("proj/src/main.c")));
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual(3, Structured(result).GetProperty("items").GetArrayLength());
        }
    }

    private static string Frames(string mainPath) =>
        $$"""{"stackFrames":[{"id":10,"name":"main","source":{"path":"{{mainPath}}"},"line":3,"column":1},{"id":11,"name":"lib","source":{"path":"/elsewhere/lib.c"},"line":7,"column":2},{"id":12,"name":"start","line":0,"column":0}]}""";

    private static async Task<(GerrisEngine Engine, FakeDebugAdapter Adapter, DebugSession Session, string SessionId)> StartSessionAsync(TempWorkspace temp, CancellationToken cancellationToken)
    {
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"}]}");
        var adapter = new FakeDebugAdapter();
        var engine = LiveEngine(temp, [], adapter);
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value;
        engine.Trust!.Grant(workspace.Root);
        var starting = engine.Debugging.StartAsync(Configuration(engine, "run"), engine.Breakpoints!, cancellationToken);
        await PlayStartAsync(adapter, ConfigurationDone);
        var managed = (await starting).Value;
        return (engine, adapter, managed.Session, managed.Id);
    }

    /// <summary>Delivers a stopped event and waits until the session has recorded a stop after <paramref name="after"/>.</summary>
    private static async Task<DebugStop> StopAsync(FakeDebugAdapter adapter, DebugSession session, long after, CancellationToken cancellationToken)
    {
        await adapter.EventAsync("stopped", StoppedBody);
        return (await session.WaitForStopAsync(after, TimeSpan.FromSeconds(10), cancellationToken)).Value;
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
