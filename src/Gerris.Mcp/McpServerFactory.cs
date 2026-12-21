using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Gerris.Mcp;

/// <summary>Serves one <see cref="McpSession"/> over a pair of streams with the official MCP SDK (stdio, pipes or in-memory).</summary>
public static class McpServerFactory
{
    /// <summary>
    /// Creates a server that answers <c>tools/list</c> with the session's tools and routes <c>tools/call</c> through
    /// <paramref name="registry"/>. The caller starts it with <see cref="McpServer.RunAsync"/>.
    /// </summary>
    /// <param name="input">Stream carrying client requests to the server; a line longer than 16 MiB fails the read with an <see cref="IOException"/>.</param>
    /// <param name="output">Stream carrying server responses to the client.</param>
    public static McpServer Create(McpSession session, McpToolRegistry registry, Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "gerris", Version = typeof(McpServerFactory).Assembly.GetName().Version?.ToString() ?? "0.0.0" },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability(), Resources = new ResourcesCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = registry.ListTools(session) }),
                CallToolHandler = (request, cancellationToken) => registry.Call(
                    session, request.Params!.Name, request.Params.Arguments, cancellationToken),
                ListResourcesHandler = (request, _) => ValueTask.FromResult(McpResources.ListResources(session, request.Params?.Cursor)),
                ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(McpResources.ListTemplates(session)),
                ReadResourceHandler = (request, _) => ValueTask.FromResult(McpResources.Read(session, request.Params!.Uri)),
            },
        };
        return McpServer.Create(new StreamServerTransport(new LineLimitStream(input), output, "gerris"), options);
    }
}
