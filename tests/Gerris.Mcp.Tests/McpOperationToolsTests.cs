using System.Text.Json;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-278: status and cancel of background operations, limited to the calling session's own ids.</summary>
[TestClass]
public sealed class McpOperationToolsTests
{
    [TestMethod]
    public async Task GetOperationStatus_FinishedOwnOperation_ReturnsCompletedWithResultText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var id = Start(session, "get_editor_status", _ => Task.FromResult(TextResult("done")));
        await session.Operations.WaitAsync(session.Owner, id, cts.Token);

        var result = await client.CallToolAsync("get_operation_status", new Dictionary<string, object?> { ["operationId"] = id }, cancellationToken: cts.Token);

        var status = Structured(result);
        Assert.AreEqual("Completed", status.GetProperty("state").GetString());
        Assert.AreEqual("done", status.GetProperty("result").GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task GetOperationStatus_UnknownId_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("get_operation_status", new Dictionary<string, object?> { ["operationId"] = "00" }, cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual("not_found", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetOperationStatus_IdOfAnotherSession_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var other = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        var id = Start(other, "get_editor_status", _ => Task.FromResult(TextResult("done")));
        await other.Operations.WaitAsync(other.Owner, id, cts.Token);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("get_operation_status", new Dictionary<string, object?> { ["operationId"] = id }, cancellationToken: cts.Token);

        Assert.AreEqual("not_found", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task CancelOperation_RunningOwnOperation_EndsCancelledAndIsIdempotent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var id = Start(session, "get_editor_status", WaitForCancel);
        var arguments = new Dictionary<string, object?> { ["operationId"] = id };

        await client.CallToolAsync("cancel_operation", arguments, cancellationToken: cts.Token);
        await session.Operations.WaitAsync(session.Owner, id, cts.Token);
        var again = await client.CallToolAsync("cancel_operation", arguments, cancellationToken: cts.Token);

        Assert.IsFalse(again.IsError ?? false);
        Assert.AreEqual("Cancelled", Structured(again).GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task CancelOperation_StartedByToolTheCallerMayNotCall_ReturnsPermissionDeniedAndKeepsRunning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var id = Start(session, "execute_command", WaitForCancel);

        var result = await client.CallToolAsync("cancel_operation", new Dictionary<string, object?> { ["operationId"] = id }, cancellationToken: cts.Token);

        Assert.AreEqual("permission_denied", McpTestHost.CodeOf(result));
        var status = await client.CallToolAsync("get_operation_status", new Dictionary<string, object?> { ["operationId"] = id }, cancellationToken: cts.Token);
        Assert.AreEqual("Running", Structured(status).GetProperty("state").GetString());
    }

    private static string Start(McpSession session, string tool, Func<CancellationToken, Task<CallToolResult>> work)
    {
        var started = session.Operations.Start(session.Owner, tool, work);
        return started.IsSuccess ? started.Value : throw new InvalidOperationException(started.Error.Message);
    }

    private static async Task<CallToolResult> WaitForCancel(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        return TextResult("unreachable");
    }

    private static CallToolResult TextResult(string text) =>
        new() { Content = [new TextContentBlock { Text = text }] };

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
