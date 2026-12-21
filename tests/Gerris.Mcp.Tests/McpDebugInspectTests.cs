using System.Text.Json;
using Gerris.Core.Results;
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

    private static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken cancellationToken)
    {
        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken);
        return Structured(workspace).GetProperty("workspaceId").GetString()!;
    }

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
