using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Security;
using Gerris.Engine;
using Gerris.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Gerris.Headless.Tests")]

namespace Gerris.Headless;

public static class Program
{
    public const string Usage = """
        usage: gerris-headless [--version] [--help] [--describe]
               gerris-headless --workspace <path> [--profile <name>] --stdio
               gerris-headless --workspace <path> [--profile <name>] --http --token-file <path> [--port <n>]
          --workspace <path>  workspace root the MCP session is bound to (required with a transport)
          --profile <name>    readonly (default), programmer, debug or full
          --stdio             serve MCP over stdin/stdout; logs go to stderr; EOF on stdin ends the process
          --http              serve Streamable HTTP at http://127.0.0.1:<port>/mcp; every request needs the bearer credential
          --token-file <path> new owner-only file the host writes its random credential to (required with --http; must not exist)
          --port <n>          loopback port for --http (default 0: an ephemeral port, printed on stderr)
          --data-dir <path>   directory the engine persists to (default none: nothing is persisted)
          --describe          print the engine's services and loaded assemblies as JSON, then exit
          --version           print the version, then exit
          --help              print this help, then exit
        """;

    public static async Task<int> Main(string[] args)
    {
        switch (args)
        {
            case ["--version"]:
                Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown");
                return 0;
            case ["--help"]:
                Console.WriteLine(Usage);
                return 0;
            case ["--describe"]:
                using (var engine = HeadlessHost.CreateEngine())
                {
                    var description = new HostDescription(
                        engine.Options.Host.ToString(),
                        engine.DescribeServices(),
                        [.. AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name ?? "?").Order(StringComparer.Ordinal)]);
                    Console.WriteLine(JsonSerializer.Serialize(description, HeadlessJson.Default.HostDescription));
                }

                return 0;
        }

        if (!ServeOptions.TryParse(args, out var serve))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        return await ServeAsync(serve).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one MCP session until stdin reaches EOF (stdio) or the process is asked to stop (SIGINT/SIGTERM). Stdout carries
    /// only protocol messages in stdio mode; everything else goes to stderr. Stopping closes the session (its operations are
    /// cancelled) and disposes the engine, which closes terminals and the workspace and releases its watchers.
    /// </summary>
    private static async Task<int> ServeAsync(ServeOptions options)
    {
        using var stop = new CancellationTokenSource();
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => RequestStop(context, stop));
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => RequestStop(context, stop));

        // Every line the host writes to stderr passes through this redactor, so configured and environment secrets stay out of logs.
        var redactor = new SecretRedactor([], EnvironmentVariables());
        using var engine = HeadlessHost.CreateEngine(options.DataDirectory);
        var opened = engine.Workspaces.Open(Path.GetFullPath(options.Workspace));
        if (!opened.IsSuccess)
        {
            Console.Error.WriteLine(redactor.Redact($"gerris-headless: cannot open workspace '{options.Workspace}': {opened.Error}"));
            return 1;
        }

        var root = opened.Value.Root;
        var tokenPath = options.Http ? Path.GetFullPath(options.TokenFile!) : null;
        if (tokenPath is not null && root.Contains(tokenPath))
        {
            Console.Error.WriteLine("gerris-headless: the token file must lie outside the workspace");
            return 1;
        }

        string? token = null;
        if (tokenPath is not null)
        {
            try
            {
                token = OwnerOnlyTokenFile.Create(tokenPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(redactor.Redact($"gerris-headless: cannot create token file '{options.TokenFile}': {error.Message}"));
                return 1;
            }
        }

        using var operations = new McpOperations(TimeProvider.System, CompletedOperationRetention);
        var registry = McpToolTable.CreateRegistry(redactor);
        try
        {
            if (token is null)
            {
                var session = new Gerris.Mcp.McpSession(engine, new McpSessionOptions(root.Path.Value, options.Profile));
                try
                {
                    await ServeStdioAsync(session, registry, stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    session.Close(operations);
                }
            }
            else
            {
                await ServeHttpAsync(options.Port, token, engine, root.Path.Value, options.Profile, registry, operations, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            if (tokenPath is not null)
            {
                File.Delete(tokenPath);
            }
        }

        return 0;
    }

    private static async Task ServeStdioAsync(Gerris.Mcp.McpSession session, McpToolRegistry registry, CancellationToken cancellationToken)
    {
        await using var server = McpServerFactory.Create(session, registry, Console.OpenStandardInput(), Console.OpenStandardOutput());
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Serves Streamable HTTP on the loopback interface only. <see cref="LoopbackHttpGuard"/> admits a request only with a
    /// loopback Host and Origin and the bearer credential. No logging provider is registered, so stderr carries only the
    /// redacted lines the host writes itself and stdout stays free of anything but protocol.
    /// </summary>
    /// <param name="onStarted">Invoked once the listener is accepting connections; tests use it to wait for readiness.</param>
    internal static async Task ServeHttpAsync(int port, string token, GerrisEngine engine, string root, McpProfile profile, McpToolRegistry registry, McpOperations operations, CancellationToken cancellationToken, Action? onStarted = null)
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
            // Each MCP session owns its own McpSession, so closing one client's session cancels only its operations.
            transport.ConfigureSessionOptions = (context, server, _) =>
            {
                var session = new Gerris.Mcp.McpSession(engine, new McpSessionOptions(root, profile));
                context.Items[SessionItem] = session;
                McpServerFactory.Configure(server, session, registry);
                return Task.CompletedTask;
            };
#pragma warning disable MCPEXP002 // RunSessionHandler is the only hook that observes a session's end; closing it cancels that client's operations.
            transport.RunSessionHandler = async (context, server, ct) =>
            {
                var session = (Gerris.Mcp.McpSession)context.Items[SessionItem]!;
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
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            Console.Error.WriteLine($"gerris-headless: MCP at {app.Urls.First()}/mcp");
            onStarted?.Invoke();
        });
        await ((IHost)app).RunAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string SessionItem = "gerris.headless.session";

    private static void RequestStop(PosixSignalContext context, CancellationTokenSource stop)
    {
        context.Cancel = true;
        stop.Cancel();
    }

    /// <summary>Environment values the redactor must keep out of tool output (G-290).</summary>
    private static IEnumerable<KeyValuePair<string, string?>> EnvironmentVariables() =>
        Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Select(entry => new KeyValuePair<string, string?>((string)entry.Key, entry.Value as string));

    /// <summary>How long a finished operation stays pollable before it is forgotten (host policy).</summary>
    private static readonly TimeSpan CompletedOperationRetention = TimeSpan.FromMinutes(10);
}

/// <summary>The parsed arguments of a serving run: exactly one of stdio or HTTP.</summary>
public sealed record ServeOptions(string Workspace, McpProfile Profile, bool Http, string? TokenFile, int Port, string? DataDirectory)
{
    /// <summary>
    /// Parses <c>--workspace &lt;path&gt; [--profile &lt;name&gt;] (--stdio | --http --token-file &lt;path&gt; [--port &lt;n&gt;])</c>;
    /// false for anything else.
    /// </summary>
    public static bool TryParse(string[] args, [NotNullWhen(true)] out ServeOptions? options)
    {
        string? workspace = null;
        string? tokenFile = null;
        var profile = McpProfile.ReadOnly;
        var stdio = false;
        var http = false;
        int? port = null;
        string? dataDirectory = null;
        options = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--stdio":
                    stdio = true;
                    break;
                case "--http":
                    http = true;
                    break;
                case "--workspace" when i + 1 < args.Length:
                    workspace = args[++i];
                    break;
                case "--profile" when i + 1 < args.Length && TryParseProfile(args[i + 1], out var parsed):
                    profile = parsed;
                    i++;
                    break;
                case "--token-file" when i + 1 < args.Length:
                    tokenFile = args[++i];
                    break;
                case "--data-dir" when i + 1 < args.Length:
                    dataDirectory = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 0 and <= 65535:
                    port = number;
                    i++;
                    break;
                default:
                    return false;
            }
        }

        if (workspace is null || stdio == http)
        {
            return false;
        }

        if (http ? tokenFile is null : tokenFile is not null || port is not null)
        {
            return false;
        }

        options = new ServeOptions(workspace, profile, http, tokenFile, port ?? 0, dataDirectory);
        return true;
    }

    private static bool TryParseProfile(string name, out McpProfile profile) =>
        Enum.TryParse(name, ignoreCase: true, out profile) && Enum.IsDefined(profile);
}

/// <summary>Headless composition: the shared engine with no UI in front of it.</summary>
public static class HeadlessHost
{
    public static GerrisEngine CreateEngine(string? dataDirectory = null) =>
        GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: dataDirectory));
}

public sealed record HostDescription(string Host, IReadOnlyList<ServiceDescription> Services, IReadOnlyList<string> LoadedAssemblies);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostDescription))]
internal sealed partial class HeadlessJson : JsonSerializerContext;
