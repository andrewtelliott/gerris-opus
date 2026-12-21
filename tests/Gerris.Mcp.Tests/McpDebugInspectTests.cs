using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Engine;
using Gerris.Languages.Definitions;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-261: the debug inspection tools list configurations and sessions and never launch anything.</summary>
[TestClass]
public sealed class McpDebugInspectTests
{
    [TestMethod]
    public async Task ListDebugConfigurations_ConfiguredEntryAndCompound_ReturnsBothWithTheirKinds()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText(".gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"},{\"name\":\"both\",\"configurations\":[\"run\"]}]}");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DebugAdapters: new Dictionary<string, ProviderCommand> { ["fake"] = new("unused") }));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("list_debug_configurations", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        var items = Structured(result).GetProperty("items");
        Assert.AreEqual("configuration", items[0].GetProperty("kind").GetString());
        Assert.AreEqual("fake", items[0].GetProperty("type").GetString());
        Assert.AreEqual("launch", items[0].GetProperty("request").GetString());
        Assert.AreEqual("compound", items[1].GetProperty("kind").GetString());
        Assert.AreEqual(0, Structured(result).GetProperty("diagnosticCount").GetInt32());
    }

    [TestMethod]
    public async Task ListDebugSessions_NothingLaunched_ReturnsEmptyPageAndStartsNoSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText(".gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"}]}");
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DebugAdapters: new Dictionary<string, ProviderCommand> { ["fake"] = new("unused") }));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync("list_debug_sessions", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(0, Structured(result).GetProperty("items").GetArrayLength());
        Assert.AreEqual(0, engine.Debugging.List().Count);
    }

    [TestMethod]
    public async Task GetDebugStatus_UnknownSessionId_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "get_debug_status",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = "missing" },
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetDebuggerCapabilities_UnknownSessionId_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var result = await client.CallToolAsync(
            "get_debugger_capabilities",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = "missing" },
            cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError ?? false);
        Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task ListDebugSessions_TwoLiveSessions_AreDistinguishableWithTheirOwnCapabilities()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"},{\"name\":\"other\",\"type\":\"fake\",\"request\":\"launch\"}]}");
        var first = new FakeDebugAdapter();
        var second = new FakeDebugAdapter();
        using var engine = LiveEngine(temp, [], first, second);
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value;
        engine.Trust!.Grant(workspace.Root);
        var starting = engine.Debugging.StartAsync(Configuration(engine, "run"), engine.Breakpoints!, cts.Token);
        await PlayStartAsync(first, """{"supportsConfigurationDoneRequest":true,"supportsStepBack":true}""");
        Assert.IsTrue((await starting).IsSuccess);
        starting = engine.Debugging.StartAsync(Configuration(engine, "other"), engine.Breakpoints!, cts.Token);
        await PlayStartAsync(second, ConfigurationDone);
        Assert.IsTrue((await starting).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var sessions = await client.CallToolAsync("list_debug_sessions", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }, cancellationToken: cts.Token);

        var items = Structured(sessions).GetProperty("items");
        Assert.AreEqual(2, items.GetArrayLength());
        var runId = items[0].GetProperty("id").GetString()!;
        var otherId = items[1].GetProperty("id").GetString()!;
        Assert.AreNotEqual(runId, otherId);
        Assert.AreEqual("run", items[0].GetProperty("name").GetString());
        Assert.AreEqual("other", items[1].GetProperty("name").GetString());
        CollectionAssert.Contains(await CapabilitiesAsync(client, workspaceId, runId, cts.Token), "supportsStepBack");
        CollectionAssert.DoesNotContain(await CapabilitiesAsync(client, workspaceId, otherId, cts.Token), "supportsStepBack");
    }

    [TestMethod]
    public async Task StartAsync_UntrustedWorkspace_DeniedBeforeTheAdapterIsStarted()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"}]}");
        var started = new List<FakeDebugAdapter>();
        using var engine = LiveEngine(temp, started, new FakeDebugAdapter());
        engine.Workspaces.Open(temp.PathOf("proj"), watch: false);

        var result = await engine.Debugging.StartAsync(Configuration(engine, "run"), engine.Breakpoints!, cts.Token);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
        Assert.AreEqual(0, engine.Debugging.List().Count);
        Assert.AreEqual(0, started.Count);
    }

    private const string ConfigurationDone = """{"supportsConfigurationDoneRequest":true}""";

    /// <summary>
    /// An engine whose debug adapter processes are the given fakes, handed out in order. Each handed-out fake is
    /// recorded in <paramref name="started"/>. Only the process start is replaced: the trust and adapter-configured
    /// gates run as in production.
    /// </summary>
    private static GerrisEngine LiveEngine(TempWorkspace temp, List<FakeDebugAdapter> started, params FakeDebugAdapter[] adapters)
    {
        Directory.CreateDirectory(temp.PathOf("data"));
        temp.WriteText("adapter/fake", string.Empty);
        var pending = new Queue<FakeDebugAdapter>(adapters);
        return GerrisEngine.Create(new EngineOptions(
            EngineHost.Headless,
            DataDirectory: temp.PathOf("data"),
            DebugAdapters: new Dictionary<string, ProviderCommand> { ["fake"] = new(temp.PathOf("adapter/fake")) })
        {
            AdapterProcessStarter = _ =>
            {
                var adapter = pending.Dequeue();
                started.Add(adapter);
                return OperationResult.Success(new DebugAdapterConnection(adapter.ClientInput, adapter.ClientOutput));
            },
        });
    }

    private static DebugConfiguration Configuration(GerrisEngine engine, string name) =>
        engine.DebugConfigurations.Current.Entries.Single(entry => entry.Name == name).Configuration!;

    /// <summary>Plays the adapter side of a complete start (initialize through launch), advertising <paramref name="capabilities"/>.</summary>
    private static async Task PlayStartAsync(FakeDebugAdapter adapter, string capabilities)
    {
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), capabilities);
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
    }

    private static async Task<List<string>> CapabilitiesAsync(McpClient client, string workspaceId, string sessionId, CancellationToken cancellationToken)
    {
        var result = await client.CallToolAsync(
            "get_debugger_capabilities",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId },
            cancellationToken: cancellationToken);
        Assert.IsFalse(result.IsError ?? false);
        return Structured(result).GetProperty("items").EnumerateArray().Select(item => item.GetString()!).ToList();
    }

    private static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken cancellationToken)
    {
        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken);
        return Structured(workspace).GetProperty("workspaceId").GetString()!;
    }

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
