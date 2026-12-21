using System.Text.Json;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>Shared setup for the document tool tests: a workspace, an engine, a session and a connected MCP client.</summary>
internal static class McpDocumentTestKit
{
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

    internal static McpSession SessionOf(GerrisEngine engine, TempWorkspace temp, McpProfile profile) =>
        new(engine, new McpSessionOptions(temp.Root, profile));
}
