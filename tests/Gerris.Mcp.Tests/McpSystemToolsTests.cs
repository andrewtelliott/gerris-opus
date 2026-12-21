using System.Text.Json;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-278: editor status, capabilities, services, bounded events and diagnostics over MCP.</summary>
[TestClass]
public sealed class McpSystemToolsTests
{
    [TestMethod]
    public async Task GetEditorStatus_OpenWorkspace_ReportsOpenWithoutAbsolutePaths()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync("get_editor_status", null, cancellationToken: cts.Token);

        var status = Structured(result);
        Assert.IsTrue(status.GetProperty("workspaceOpen").GetBoolean());
        Assert.IsFalse(status.GetRawText().Contains(temp.Root, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task GetCapabilities_ReadOnlyProfile_ListsReadToolsOnly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync("get_capabilities", null, cancellationToken: cts.Token);

        var tools = Structured(result).GetProperty("tools").EnumerateArray().Select(tool => tool.GetString()).ToList();
        Assert.IsTrue(tools.Contains("get_capabilities"));
        Assert.IsFalse(tools.Contains("execute_command"));
        Assert.IsFalse(tools.Contains("set_setting"));
    }

    [TestMethod]
    public async Task GetActiveServices_Headless_ListsRunningEngineServices()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync("get_active_services", null, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.IsTrue(Structured(result).GetProperty("services").GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task GetEvents_MaxCountOne_ReturnsAtMostOneEvent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync(
            "get_events",
            new Dictionary<string, object?> { ["afterSequence"] = 0, ["maxCount"] = 1 },
            cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.IsTrue(Structured(result).GetProperty("events").GetArrayLength() <= 1);
    }

    [TestMethod]
    public async Task GetServiceDiagnostics_Default_ReturnsPageWithoutError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        await using var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);

        var result = await client.CallToolAsync("get_service_diagnostics", null, cancellationToken: cts.Token);

        Assert.IsFalse(result.IsError ?? false);
        Assert.AreEqual(JsonValueKind.Array, Structured(result).GetProperty("items").ValueKind);
    }

    private static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, McpProfile profile, CancellationToken cancellationToken)
    {
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, profile));
        return await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cancellationToken);
    }

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
