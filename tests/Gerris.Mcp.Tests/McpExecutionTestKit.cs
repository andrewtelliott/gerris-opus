using System.Text;
using System.Text.Json;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>Shared setup for the build, run and project tool tests: a trusted workspace with a declared command file.</summary>
internal static class McpExecutionTestKit
{
    internal static readonly TimeSpan Bound = TimeSpan.FromSeconds(120);

    /// <summary>A workspace <c>proj</c> with <c>.gerris/execution.json</c> declaring <paramref name="commandsJson"/>, trusted when <paramref name="trusted"/>.</summary>
    internal static (GerrisEngine Engine, Gerris.Core.Workspaces.Workspace Workspace) OpenTrusted(TempWorkspace temp, string commandsJson, bool trusted = true)
    {
        temp.CreateDirectory("data");
        temp.WriteText("proj/.gerris/execution.json", "{ \"version\": 1, \"commands\": [" + commandsJson + "] }");
        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data")));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        if (trusted)
        {
            engine.Trust!.Grant(workspace.Root);
        }

        return (engine, workspace);
    }

    /// <summary>A declared command: <paramref name="kind"/> with an absolute executable and arguments.</summary>
    internal static string Command(string id, string kind, string executable, params string[] args) =>
        "{ \"id\": " + Json(id) + ", \"kind\": " + Json(kind) + ", \"description\": " + Json(id + " command")
        + ", \"executable\": " + Json(executable) + ", \"args\": [" + string.Join(", ", args.Select(Json)) + "] }";

    /// <summary>Writes an executable POSIX shell script and returns its absolute path. POSIX only.</summary>
    internal static string Script(TempWorkspace temp, string name, string body)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The fixture scripts are POSIX shell scripts.");
        }

        var path = temp.WriteText("tools/" + name, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>A session authorised for the <c>proj</c> workspace that <see cref="OpenTrusted"/> opened.</summary>
    internal static McpSession SessionOf(GerrisEngine engine, TempWorkspace temp, McpProfile profile) =>
        new(engine, new McpSessionOptions(temp.PathOf("proj"), profile));

    internal static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");

    internal static Dictionary<string, object?> Args(string workspaceId, params (string Key, object? Value)[] values)
    {
        var args = new Dictionary<string, object?> { ["workspaceId"] = workspaceId };
        foreach (var (key, value) in values)
        {
            args[key] = value;
        }

        return args;
    }

    internal static async Task<string> WorkspaceIdAsync(McpClient client, CancellationToken ct) =>
        Structured(await client.CallToolAsync("get_workspace", null, cancellationToken: ct)).GetProperty("workspaceId").GetString()!;

    /// <summary>Waits, bounded, until the engine's operation for <paramref name="commandId"/> has finished.</summary>
    internal static async Task AwaitFinishedAsync(GerrisEngine engine, string commandId)
    {
        var operation = engine.Execution!.List().Single(op => op.CommandId == commandId);
        var finished = await Task.WhenAny(operation.Completion, Task.Delay(Bound));
        Assert.AreSame(operation.Completion, finished, "The operation did not finish within the bound.");
    }

    private static string Json(string value) => JsonSerializer.Serialize(value);
}
