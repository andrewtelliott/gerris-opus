using System.Text.Json;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.Languages.Definitions;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// Live debug sessions for the MCP debug tests: an engine whose adapter processes are <see cref="FakeDebugAdapter"/>s
/// handed out in order, and the adapter side of a complete start. Only the process start is replaced.
/// </summary>
internal static class LiveDebugFixture
{
    internal const string ConfigurationDone = """{"supportsConfigurationDoneRequest":true}""";

    /// <summary>
    /// An engine whose debug adapter processes are the given fakes, handed out in order. Each handed-out fake is
    /// recorded in <paramref name="started"/>. Only the process start is replaced: the trust and adapter-configured
    /// gates run as in production.
    /// </summary>
    internal static GerrisEngine LiveEngine(TempWorkspace temp, List<FakeDebugAdapter> started, params FakeDebugAdapter[] adapters)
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

    internal static DebugConfiguration Configuration(GerrisEngine engine, string name) =>
        engine.DebugConfigurations.Current.Entries.Single(entry => entry.Name == name).Configuration!;

    /// <summary>Plays the adapter side of a complete start (initialize through launch), advertising <paramref name="capabilities"/>.</summary>
    internal static async Task PlayStartAsync(FakeDebugAdapter adapter, string capabilities)
    {
        await adapter.RespondAsync(await adapter.ReceiveAsync("initialize"), capabilities);
        var launch = await adapter.ReceiveAsync("launch");
        await adapter.EventAsync("initialized");
        await adapter.RespondAsync(await adapter.ReceiveAsync("configurationDone"));
        await adapter.RespondAsync(launch);
    }

    internal static async Task<List<string>> CapabilitiesAsync(McpClient client, string workspaceId, string sessionId, CancellationToken cancellationToken)
    {
        var result = await client.CallToolAsync(
            "get_debugger_capabilities",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["sessionId"] = sessionId },
            cancellationToken: cancellationToken);
        Assert.IsFalse(result.IsError ?? false);
        return Structured(result).GetProperty("items").EnumerateArray().Select(item => item.GetString()!).ToList();
    }

    internal static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken cancellationToken)
    {
        var workspace = await client.CallToolAsync("get_workspace", null, cancellationToken: cancellationToken);
        return Structured(workspace).GetProperty("workspaceId").GetString()!;
    }

    internal static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
