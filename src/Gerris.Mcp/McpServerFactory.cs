using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Gerris.Mcp;

/// <summary>Serves one <see cref="McpSession"/> with the official MCP SDK (stdio, pipes, in-memory or HTTP).</summary>
public static class McpServerFactory
{
    /// <summary>
    /// Sets the server identity and handlers: <c>tools/list</c> answers with the session's tools and <c>tools/call</c>
    /// routes through <paramref name="registry"/>; <c>resources/*</c> is answered by the registry's read path, so tool
    /// and resource results share one redaction exit. Both stream and HTTP hosts use this.
    /// </summary>
    public static void Configure(McpServerOptions options, McpSession session, McpToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(registry);

        options.ServerInfo = new Implementation { Name = "gerris", Version = typeof(McpServerFactory).Assembly.GetName().Version?.ToString() ?? "0.0.0" };
        options.Capabilities = new ServerCapabilities { Tools = new ToolsCapability(), Resources = new ResourcesCapability() };
        options.Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = registry.ListTools(session) }),
            CallToolHandler = (request, cancellationToken) => registry.Call(
                session, request.Params!.Name, request.Params.Arguments, cancellationToken),
            ListResourcesHandler = (request, _) => ValueTask.FromResult(McpResources.ListResources(session, request.Params?.Cursor)),
            ListResourceTemplatesHandler = (_, _) => ValueTask.FromResult(McpResources.ListTemplates(session)),
            ReadResourceHandler = (request, _) => ValueTask.FromResult(registry.ReadResource(session, request.Params!.Uri)),
        };
    }

    /// <summary>
    /// Creates a server that answers over a pair of streams. The caller starts it with <see cref="McpServer.RunAsync"/>.
    /// </summary>
    /// <param name="input">Stream carrying client requests to the server; a line longer than 16 MiB fails the read with an <see cref="IOException"/>.</param>
    /// <param name="output">Stream carrying server responses to the client.</param>
    public static McpServer Create(McpSession session, McpToolRegistry registry, Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var options = new McpServerOptions();
        Configure(options, session, registry);
        return McpServer.Create(new StreamServerTransport(new LineLimitStream(input), output, "gerris"), options);
    }
}
