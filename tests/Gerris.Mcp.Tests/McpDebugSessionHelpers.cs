using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using static Gerris.Mcp.Tests.LiveDebugFixture;

namespace Gerris.Mcp.Tests;

/// <summary>Shared setup of the debug-tool tests: a started fake session, a stop, and an MCP client over it.</summary>
internal static class McpDebugSessionHelpers
{
    internal const string StoppedBody = """{"reason":"breakpoint","threadId":1,"allThreadsStopped":true}""";

    internal static async Task<(GerrisEngine Engine, FakeDebugAdapter Adapter, DebugSession Session, string SessionId)> StartSessionAsync(TempWorkspace temp, CancellationToken cancellationToken, string capabilities = ConfigurationDone)
    {
        temp.WriteText("proj/.gerris/debug.json", "{\"configurations\":[{\"name\":\"run\",\"type\":\"fake\",\"request\":\"launch\"}]}");
        var adapter = new FakeDebugAdapter();
        var engine = LiveEngine(temp, [], adapter);
        var workspace = engine.Workspaces.Open(temp.PathOf("proj"), watch: false).Value;
        engine.Trust!.Grant(workspace.Root);
        var starting = engine.Debugging.StartAsync(Configuration(engine, "run"), engine.Breakpoints!, cancellationToken);
        await PlayStartAsync(adapter, capabilities);
        var managed = (await starting).Value;
        return (engine, adapter, managed.Session, managed.Id);
    }

    /// <summary>Delivers a stopped event and waits until the session has recorded a stop after <paramref name="after"/>.</summary>
    internal static async Task<DebugStop> StopAsync(FakeDebugAdapter adapter, DebugSession session, long after, CancellationToken cancellationToken)
    {
        await adapter.EventAsync("stopped", StoppedBody);
        return (await session.WaitForStopAsync(after, TimeSpan.FromSeconds(10), cancellationToken)).Value;
    }

    internal static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, McpProfile profile, CancellationToken cancellationToken)
    {
        var session = new McpSession(engine, new McpSessionOptions(temp.PathOf("proj"), profile));
        return await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cancellationToken);
    }

    internal static Dictionary<string, object?> Args(string workspaceId, params (string Key, object? Value)[] extra)
    {
        var arguments = new Dictionary<string, object?> { ["workspaceId"] = workspaceId };
        foreach (var (key, value) in extra)
        {
            arguments[key] = value;
        }

        return arguments;
    }
}
