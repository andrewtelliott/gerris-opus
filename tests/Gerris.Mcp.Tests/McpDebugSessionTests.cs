using Gerris.Core.Results;
using Gerris.Debugging.Tests;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Gerris.Mcp.Tests.LiveDebugFixture;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-262: the debug lifecycle tools start, attach, stop and restart sessions through the engine's adapter gates.
/// Each start blocks until the adapter answers the handshake, so the test plays the adapter side alongside the call.
/// </summary>
[TestClass]
public sealed class McpDebugSessionTests
{
    private const string Configurations = """
        {"configurations":[
          {"name":"run","type":"fake","request":"launch"},
          {"name":"attach","type":"fake","request":"attach"},
          {"name":"other","type":"fake","request":"launch"},
          {"name":"both","configurations":["run","other"]},
          {"name":"ghost","type":"missing","request":"launch"}]}
        """;

    private const string Restartable = """{"supportsConfigurationDoneRequest":true,"supportsRestartRequest":true}""";

    [TestMethod]
    public async Task StartDebugging_LaunchConfiguration_StartsItThroughTheAdapterSeam()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var adapter = new FakeDebugAdapter();
        var started = new List<FakeDebugAdapter>();
        using var engine = LiveEngine(temp, started, adapter);
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var starting = CallAsync(client, "start_debugging", workspaceId, "configurationName", "run", cts.Token);
        await PlayStartAsync(adapter, ConfigurationDone);
        var result = await starting;

        Assert.IsFalse(result.IsError ?? false);
        var sessions = Structured(result).GetProperty("sessions");
        Assert.AreEqual(1, sessions.GetArrayLength());
        Assert.AreEqual("run", sessions[0].GetProperty("name").GetString());
        Assert.AreSame(adapter, started.Single());
    }

    [TestMethod]
    public async Task StartDebugging_Compound_StartsEachMemberInItsListedOrder()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var first = new FakeDebugAdapter();
        var second = new FakeDebugAdapter();
        var started = new List<FakeDebugAdapter>();
        using var engine = LiveEngine(temp, started, first, second);
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var starting = CallAsync(client, "start_debugging", workspaceId, "configurationName", "both", cts.Token);
        await PlayStartAsync(first, ConfigurationDone);
        await PlayStartAsync(second, ConfigurationDone);
        var result = await starting;

        Assert.IsFalse(result.IsError ?? false);
        var sessions = Structured(result).GetProperty("sessions");
        Assert.AreEqual(2, sessions.GetArrayLength());
        Assert.AreEqual("run", sessions[0].GetProperty("name").GetString());
        Assert.AreEqual("other", sessions[1].GetProperty("name").GetString());
        Assert.AreSame(first, started[0]);
        Assert.AreSame(second, started[1]);
    }

    [TestMethod]
    public async Task StartDebugging_UntrustedWorkspace_DeniedBeforeTheAdapterIsStarted()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var started = new List<FakeDebugAdapter>();
        using var engine = LiveEngine(temp, started, new FakeDebugAdapter());
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await CallAsync(client, "start_debugging", workspaceId, "configurationName", "run", cts.Token);

        Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        Assert.AreEqual(0, started.Count);
        Assert.AreEqual(0, engine.Debugging.List().Count);
    }

    [TestMethod]
    public async Task StartDebugging_AdapterTypeNotConfigured_ReturnsProviderUnavailableAndStartsNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var started = new List<FakeDebugAdapter>();
        using var engine = LiveEngine(temp, started, new FakeDebugAdapter());
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await CallAsync(client, "start_debugging", workspaceId, "configurationName", "ghost", cts.Token);

        Assert.AreEqual(ErrorCodes.ProviderUnavailable, McpTestHost.CodeOf(result));
        Assert.AreEqual(0, started.Count);
    }

    [TestMethod]
    public async Task StartDebugging_UnknownConfiguration_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        using var engine = LiveEngine(temp, [], new FakeDebugAdapter());
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await CallAsync(client, "start_debugging", workspaceId, "configurationName", "nope", cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task AttachDebugger_LaunchConfiguration_ReturnsInvalidArgumentAndStartsNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var started = new List<FakeDebugAdapter>();
        using var engine = LiveEngine(temp, started, new FakeDebugAdapter());
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await CallAsync(client, "attach_debugger", workspaceId, "configurationName", "run", cts.Token);

        Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        Assert.AreEqual(0, started.Count);
    }

    [TestMethod]
    public async Task StopDebugging_LiveSession_DisconnectsItsAdapter()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var adapter = new FakeDebugAdapter();
        using var engine = LiveEngine(temp, [], adapter);
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        var sessionId = await StartLiveSessionAsync(client, workspaceId, adapter, "run", ConfigurationDone, cts.Token);

        var stopping = CallAsync(client, "stop_debugging", workspaceId, "sessionId", sessionId, cts.Token);
        await adapter.RespondAsync(await adapter.ReceiveAsync("disconnect"));
        var result = await stopping;

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(sessionId, Structured(result).GetProperty("sessionId").GetString());
    }

    [TestMethod]
    public async Task StopDebugging_UnknownSession_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        using var engine = LiveEngine(temp, [], new FakeDebugAdapter());
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await CallAsync(client, "stop_debugging", workspaceId, "sessionId", "debug-404", cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task RestartDebugging_LiveSessionWithRestartSupport_RestartsTheSameSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        var adapter = new FakeDebugAdapter();
        using var engine = LiveEngine(temp, [], adapter);
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        var sessionId = await StartLiveSessionAsync(client, workspaceId, adapter, "run", Restartable, cts.Token);

        var restarting = CallAsync(client, "restart_debugging", workspaceId, "sessionId", sessionId, cts.Token);
        await adapter.RespondAsync(await adapter.ReceiveAsync("restart"));
        var result = await restarting;

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(sessionId, Structured(result).GetProperty("id").GetString());
    }

    [TestMethod]
    public async Task RestartDebugging_UnknownSession_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", Configurations);
        using var engine = LiveEngine(temp, [], new FakeDebugAdapter());
        Trust(engine, temp.PathOf("proj"));
        await using var client = await ConnectAsync(engine, temp.PathOf("proj"), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await CallAsync(client, "restart_debugging", workspaceId, "sessionId", "debug-404", cts.Token);

        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    private static void Trust(GerrisEngine engine, string projectPath) =>
        engine.Trust!.Grant(engine.Workspaces.Open(projectPath, watch: false).Value.Root);

    /// <summary>Connects an MCP client whose session may start and stop debug sessions.</summary>
    private static Task<McpClient> ConnectAsync(GerrisEngine engine, string projectPath, CancellationToken cancellationToken) =>
        McpTestHost.ConnectAsync(new McpSession(engine, new McpSessionOptions(projectPath, McpProfile.Debug)), McpToolTable.CreateRegistry(), cancellationToken);

    private static ValueTask<CallToolResult> CallAsync(McpClient client, string tool, string workspaceId, string argumentName, string argumentValue, CancellationToken cancellationToken) =>
        client.CallToolAsync(
            tool,
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, [argumentName] = argumentValue },
            cancellationToken: cancellationToken);

    /// <summary>Starts a launch configuration through the tool, playing the adapter's handshake, and returns the new session id.</summary>
    private static async Task<string> StartLiveSessionAsync(McpClient client, string workspaceId, FakeDebugAdapter adapter, string configurationName, string capabilities, CancellationToken cancellationToken)
    {
        var starting = CallAsync(client, "start_debugging", workspaceId, "configurationName", configurationName, cancellationToken);
        await PlayStartAsync(adapter, capabilities);
        var result = await starting;
        Assert.IsFalse(result.IsError ?? false);
        return Structured(result).GetProperty("sessions")[0].GetProperty("id").GetString()!;
    }
}
