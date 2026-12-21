using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;
using static Gerris.Mcp.Tests.LiveDebugFixture;
using static Gerris.Mcp.Tests.McpDebugSessionHelpers;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-269: <c>evaluate_expression</c> runs an expression in the debuggee and needs Execute and a trusted workspace; the
/// session-owned watches (<c>add_watch</c>, <c>remove_watch</c>) are the same list the Debug panel shows.
/// </summary>
[TestClass]
public sealed class McpDebugExpressionTests
{
    private const string EvaluateBody = """{"result":"3","type":"int","variablesReference":0}""";
    private const string Restartable = """{"supportsConfigurationDoneRequest":true,"supportsRestartRequest":true}""";

    [TestMethod]
    public async Task EvaluateExpression_StoppedGlobalScope_ReturnsTheResult()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("evaluate_expression", Args(workspaceId, ("expression", "x + 2")), cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("evaluate"), EvaluateBody);
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual("3", Structured(result).GetProperty("result").GetString());
        }
    }

    [TestMethod]
    public async Task EvaluateExpression_FrameArgumentsPartlyGiven_ReturnsInvalidArgumentWithoutAdapterCall()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _, _, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("evaluate_expression", Args(workspaceId, ("expression", "x"), ("threadId", 1)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
            Assert.AreEqual("frame_incomplete", ReasonOf(result));
        }
    }

    [TestMethod]
    public async Task EvaluateExpression_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _, _, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("evaluate_expression", Args(workspaceId, ("expression", "x")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task EvaluateExpression_RevokedTrust_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            Assert.IsTrue(engine.Trust!.Revoke(WorkspaceRoot.Open(temp.PathOf("proj")).Value!).IsSuccess);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("evaluate_expression", Args(workspaceId, ("expression", "x")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task AddWatch_RunningSession_ReturnsTheWatchAndTheUiListSeesIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _, _, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("add_watch", Args(workspaceId, ("expression", "x")), cancellationToken: cts.Token);

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual(1, Structured(result).GetProperty("watchId").GetInt32());
            var watches = engine.Debugging.Active!.Watches.Watches;
            Assert.AreEqual(1, watches.Count);
            Assert.AreEqual("x", watches[0].Expression);
        }
    }

    [TestMethod]
    public async Task AddWatch_UiAddedWatch_IsReturnedByGetWatchValuesAfterStop()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, session, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await StopAsync(adapter, session, 0, cts.Token);
            // The Debug panel adds to the same list the MCP tools read.
            Assert.IsTrue(engine.Debugging.Active!.Watches.Add("y").IsSuccess);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var call = client.CallToolAsync("get_watch_values", Args(workspaceId), cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("evaluate"), EvaluateBody);
            var result = await call;

            Assert.IsFalse(result.IsError ?? false);
            var items = Structured(result).GetProperty("items");
            Assert.AreEqual(1, items.GetArrayLength());
            Assert.AreEqual("y", items[0].GetProperty("expression").GetString());
            Assert.AreEqual("3", items[0].GetProperty("result").GetString());
        }
    }

    [TestMethod]
    public async Task AddWatch_RevokedTrust_ReturnsPermissionDeniedAndKeepsNoWatch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _, _, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            Assert.IsTrue(engine.Trust!.Revoke(WorkspaceRoot.Open(temp.PathOf("proj")).Value!).IsSuccess);
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("add_watch", Args(workspaceId, ("expression", "x")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
            Assert.AreEqual(0, engine.Debugging.Active!.Watches.Watches.Count);
        }
    }

    [TestMethod]
    public async Task AddWatch_ForeignSessionId_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _, _, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("add_watch", Args(workspaceId, ("sessionId", "debug-999"), ("expression", "x")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task RemoveWatch_AddedWatch_RemovesItFromTheUiList()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _, _, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);
            var added = await client.CallToolAsync("add_watch", Args(workspaceId, ("expression", "x")), cancellationToken: cts.Token);
            var watchId = Structured(added).GetProperty("watchId").GetInt32();

            var result = await client.CallToolAsync("remove_watch", Args(workspaceId, ("watchId", watchId)), cancellationToken: cts.Token);

            Assert.IsFalse(result.IsError ?? false);
            Assert.AreEqual(0, engine.Debugging.Active!.Watches.Watches.Count);
        }
    }

    [TestMethod]
    public async Task RemoveWatch_UnknownId_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _, _, _) = await StartSessionAsync(temp, cts.Token);
        using (engine)
        {
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("remove_watch", Args(workspaceId, ("watchId", 7)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError ?? false);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task RestartDebugging_WatchAdded_KeepsTheWatchInTheRestartedSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, adapter, _, sessionId) = await StartSessionAsync(temp, cts.Token, Restartable);
        using (engine)
        {
            await using var client = await ConnectAsync(engine, temp, McpProfile.Debug, cts.Token);
            var workspaceId = await WorkspaceIdAsync(client, cts.Token);
            await client.CallToolAsync("add_watch", Args(workspaceId, ("expression", "x")), cancellationToken: cts.Token);

            var restarting = client.CallToolAsync("restart_debugging", Args(workspaceId, ("sessionId", sessionId)), cancellationToken: cts.Token);
            await adapter.RespondAsync(await adapter.ReceiveAsync("restart"));
            var result = await restarting;

            Assert.IsFalse(result.IsError ?? false);
            var watches = engine.Debugging.Active!.Watches.Watches;
            Assert.AreEqual(1, watches.Count);
            Assert.AreEqual("x", watches[0].Expression);
        }
    }

    private static string ReasonOf(CallToolResult result) =>
        (result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content."))
        .GetProperty("details").GetProperty("reason").GetString()!;
}
