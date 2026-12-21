using Gerris.Mcp;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Architecture.Tests.Races;

/// <summary>G-292: connects the official MCP client to a server over an in-memory pipe, and reads a tool error's stable code.</summary>
internal static class McpRaceHost
{
    /// <summary>Starts a server for <paramref name="session"/> and <paramref name="registry"/> and returns a connected client.</summary>
    public static async Task<McpClient> ConnectAsync(McpSession session, McpToolRegistry registry, CancellationToken cancellationToken)
    {
        var pair = InMemoryTransport.CreatePair();
        var server = McpServerFactory.Create(session, registry, pair.Server.Input, pair.Server.Output);
        // The server ends when the client disconnects; the test's cancellation token bounds it if a test fails.
        _ = server.RunAsync(cancellationToken);
        return await McpClient.CreateAsync(
                new StreamClientTransport(pair.Client.Output, pair.Client.Input), null, null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The <c>code</c> of a failed tool result: one of the pinned <see cref="Gerris.Core.Results.ErrorCodes"/>.</summary>
    public static string CodeOf(CallToolResult result) =>
        (result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content."))
        .GetProperty("code").GetString()!;
}
