using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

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

        string? token = null;
        if (options.Http)
        {
            try
            {
                token = OwnerOnlyTokenFile.Create(Path.GetFullPath(options.TokenFile!));
            }
            catch (IOException error)
            {
                Console.Error.WriteLine($"gerris-headless: cannot create token file '{options.TokenFile}': {error.Message}");
                return 1;
            }
        }

        using var engine = HeadlessHost.CreateEngine();
        var opened = engine.Workspaces.Open(Path.GetFullPath(options.Workspace));
        if (!opened.IsSuccess)
        {
            Console.Error.WriteLine($"gerris-headless: cannot open workspace '{options.Workspace}': {opened.Error}");
            return 1;
        }

        var session = new Gerris.Mcp.McpSession(engine, new McpSessionOptions(opened.Value.Root.Path.Value, options.Profile));
        using var operations = new McpOperations(TimeProvider.System, CompletedOperationRetention);
        var registry = McpToolTable.CreateRegistry(new SecretRedactor([], EnvironmentVariables()));
        try
        {
            if (token is null)
            {
                await ServeStdioAsync(session, registry, stop.Token).ConfigureAwait(false);
            }
            else
            {
                await ServeHttpAsync(options.Port, token, session, registry, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            session.Close(operations);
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
    /// loopback Host and Origin and the bearer credential. Logs go to stderr so stdout stays free of anything but protocol.
    /// </summary>
    private static async Task ServeHttpAsync(int port, string token, Gerris.Mcp.McpSession session, McpToolRegistry registry, CancellationToken cancellationToken)
    {
        var expected = Encoding.UTF8.GetBytes(token);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddMcpServer(server => McpServerFactory.Configure(server, session, registry)).WithHttpTransport();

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
        app.Lifetime.ApplicationStarted.Register(() => Console.Error.WriteLine($"gerris-headless: MCP at {app.Urls.First()}/mcp"));
        await ((IHost)app).RunAsync(cancellationToken).ConfigureAwait(false);
    }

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
public sealed record ServeOptions(string Workspace, McpProfile Profile, bool Http, string? TokenFile, int Port)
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

        options = new ServeOptions(workspace, profile, http, tokenFile, port ?? 0);
        return true;
    }

    private static bool TryParseProfile(string name, out McpProfile profile) =>
        Enum.TryParse(name, ignoreCase: true, out profile) && Enum.IsDefined(profile);
}

/// <summary>Headless composition: the shared engine with no UI in front of it.</summary>
public static class HeadlessHost
{
    public static GerrisEngine CreateEngine() => GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
}

public sealed record HostDescription(string Host, IReadOnlyList<ServiceDescription> Services, IReadOnlyList<string> LoadedAssemblies);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostDescription))]
internal sealed partial class HeadlessJson : JsonSerializerContext;
