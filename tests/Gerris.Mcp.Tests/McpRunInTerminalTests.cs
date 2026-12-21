using System.Diagnostics;
using System.Text.Json;
using Gerris.Debugging.Tests;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Gerris.Mcp.Tests.LiveDebugFixture;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-214: a debug adapter's <c>runInTerminal</c> request starts a real terminal process in the trusted workspace, the
/// reply carries its pid, and ending the debug session ends that process.
/// </summary>
[TestClass]
public sealed class McpRunInTerminalTests
{
    private const string Configurations = """{"configurations":[{"name":"run","type":"fake","request":"launch"}]}""";

    [TestMethod]
    public async Task StartDebugging_RunInTerminalRequest_AnswersWithLiveProcessIdAndAnnouncesSupport()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var adapter = new FakeDebugAdapter();
        using var engine = LiveEngine(temp, [], adapter);
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var starting = CallAsync(client, "start_debugging", workspaceId, "configurationName", "run", cts.Token);
        var initialize = await adapter.ReceiveAsync("initialize");
        Assert.IsTrue(initialize.Arguments.GetProperty("supportsRunInTerminalRequest").GetBoolean());
        await adapter.SendRawAsync(RunInTerminal(temp.PathOf("proj")));
        var reply = JsonDocument.Parse(await adapter.ReceiveRawAsync() ?? throw new AssertFailedException("No reply to runInTerminal."));
        Assert.IsTrue(reply.RootElement.GetProperty("success").GetBoolean());
        var processId = reply.RootElement.GetProperty("body").GetProperty("processId").GetInt32();
        Assert.IsTrue(IsRunning(processId), $"Process {processId} is not running.");

        await adapter.RespondAsync(initialize, ConfigurationDone);
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var result = await starting;
        Assert.IsFalse(result.IsError ?? false);
        Assert.IsTrue(IsRunning(processId));
    }

    [TestMethod]
    public async Task StopDebugging_SessionWithTerminalProcess_EndsThatProcess()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var adapter = new FakeDebugAdapter();
        using var engine = LiveEngine(temp, [], adapter);
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var starting = CallAsync(client, "start_debugging", workspaceId, "configurationName", "run", cts.Token);
        var initialize = await adapter.ReceiveAsync("initialize");
        await adapter.SendRawAsync(RunInTerminal(temp.PathOf("proj")));
        var reply = JsonDocument.Parse(await adapter.ReceiveRawAsync() ?? throw new AssertFailedException("No reply to runInTerminal."));
        var processId = reply.RootElement.GetProperty("body").GetProperty("processId").GetInt32();
        await adapter.RespondAsync(initialize, ConfigurationDone);
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
        var sessionId = Structured(await starting).GetProperty("sessions")[0].GetProperty("id").GetString()!;

        var stopping = CallAsync(client, "stop_debugging", workspaceId, "sessionId", sessionId, cts.Token);
        await adapter.RespondAsync(await adapter.ReceiveAsync("disconnect"));
        Assert.IsFalse((await stopping).IsError ?? false);

        await WaitUntilExitedAsync(processId, cts.Token);
    }

    /// <summary>A <c>runInTerminal</c> reverse request that asks for <c>sleep 300</c> in the project directory.</summary>
    private static string RunInTerminal(string cwd) =>
        "{\"seq\":$seq,\"type\":\"request\",\"command\":\"runInTerminal\",\"arguments\":"
        + JsonSerializer.Serialize(new { kind = "integrated", title = "app", cwd, args = new[] { "/bin/sleep", "300" } })
        + "}";

    private static bool IsRunning(int processId)
    {
        try
        {
            return !Process.GetProcessById(processId).HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Polls until the process is gone; the bound is the test's cancellation token, not a fixed delay.</summary>
    private static async Task WaitUntilExitedAsync(int processId, CancellationToken cancellationToken)
    {
        while (IsRunning(processId))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    private static void Trust(GerrisEngine engine, string projectPath) =>
        engine.Trust!.Grant(engine.Workspaces.Open(projectPath, watch: false).Value.Root);

    private static Task<McpClient> ConnectAsync(GerrisEngine engine, string projectPath, CancellationToken cancellationToken) =>
        McpTestHost.ConnectAsync(new McpSession(engine, new McpSessionOptions(projectPath, McpProfile.Debug)), McpToolTable.CreateRegistry(), cancellationToken);

    private static ValueTask<CallToolResult> CallAsync(McpClient client, string tool, string workspaceId, string argumentName, string argumentValue, CancellationToken cancellationToken) =>
        client.CallToolAsync(
            tool,
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, [argumentName] = argumentValue },
            cancellationToken: cancellationToken);
}
