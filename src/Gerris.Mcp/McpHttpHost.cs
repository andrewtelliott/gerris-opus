using System.Net;
using System.Text;
using Gerris.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gerris.Mcp;

/// <summary>
/// The loopback Streamable HTTP endpoint (G-239) shared by the headless host and the desktop host (G-285). Each MCP client
/// session owns one <see cref="McpSession"/> over the engine, so closing a client cancels only its operations.
/// </summary>
public static class McpHttpHost
{
    private const string SessionItem = "gerris.mcp.session";

    /// <summary>
    /// Serves <c>/mcp</c> on the loopback interface until <paramref name="cancellationToken"/> is cancelled, then releases
    /// the listener. <see cref="LoopbackHttpGuard"/> admits a request only with a loopback Host and Origin and the bearer
    /// credential. No logging provider is registered, so the host's own output is the only thing its callers print.
    /// </summary>
    /// <param name="port">Loopback port; 0 picks an ephemeral one.</param>
    /// <param name="onStarted">Invoked once the listener accepts connections, with the full endpoint URL.</param>
    public static async Task RunAsync(int port, string token, GerrisEngine engine, string root, McpProfile profile, McpToolRegistry registry, McpOperations operations, Action<string>? onStarted, CancellationToken cancellationToken)
    {
        var expected = Encoding.UTF8.GetBytes(token);
        // An empty builder reads no appsettings.json, environment or command-line configuration: a repository used as
        // the working directory cannot widen the listener. The only endpoint is the loopback port set here.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        builder.Services.AddRouting();
        builder.Services.AddMcpServer().WithHttpTransport(transport =>
        {
            // The SDK defaults to stateless per-request sessions for the 2026-07-28 revision, which would give every
            // request a new owner and cancel each operation when its call returns. Operations need a session that persists.
            transport.SessionMode = ModelContextProtocol.AspNetCore.HttpServerSessionMode.Stateful;
            transport.ConfigureSessionOptions = (context, server, _) =>
            {
                var session = new McpSession(engine, new McpSessionOptions(root, profile));
                context.Items[SessionItem] = session;
                McpServerFactory.Configure(server, session, registry);
                return Task.CompletedTask;
            };
#pragma warning disable MCPEXP002 // RunSessionHandler is the only hook that observes a session's end; closing it cancels that client's operations.
            transport.RunSessionHandler = async (context, server, ct) =>
            {
                var session = (McpSession)context.Items[SessionItem]!;
                try
                {
                    await server.RunAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    session.Close(operations);
                }
            };
#pragma warning restore MCPEXP002
        });

        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (LoopbackHttpGuard.Refuse(context.Request, expected) is { } status)
            {
                context.Response.StatusCode = status;
                if (status == StatusCodes.Status401Unauthorized)
                {
                    context.Response.Headers["WWW-Authenticate"] = "Bearer";
                }

                return;
            }

            await next(context).ConfigureAwait(false);
        });
        app.MapMcp("/mcp");
        app.Lifetime.ApplicationStarted.Register(() => onStarted?.Invoke(app.Urls.First() + "/mcp"));
        await ((IHost)app).RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
