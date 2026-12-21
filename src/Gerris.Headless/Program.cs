using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Security;
using Gerris.Engine;
using Gerris.Mcp;

namespace Gerris.Headless;

public static class Program
{
    public const string Usage = """
        usage: gerris-headless [--version] [--help] [--describe]
               gerris-headless --workspace <path> [--profile <name>] --stdio
          --workspace <path>  workspace root the MCP session is bound to (required with --stdio)
          --profile <name>    readonly (default), programmer, debug or full
          --stdio             serve MCP over stdin/stdout; logs go to stderr; EOF on stdin ends the process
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

        return await ServeStdioAsync(serve).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one MCP session over stdin/stdout until stdin reaches EOF or the process is asked to stop (SIGINT/SIGTERM).
    /// Stdout carries only protocol messages; everything else goes to stderr. Stopping closes the session (its operations
    /// are cancelled) and disposes the engine, which closes terminals and the workspace and releases its watchers.
    /// </summary>
    private static async Task<int> ServeStdioAsync(ServeOptions options)
    {
        using var stop = new CancellationTokenSource();
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => RequestStop(context, stop));
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => RequestStop(context, stop));

        using var engine = HeadlessHost.CreateEngine();
        var opened = engine.Workspaces.Open(Path.GetFullPath(options.Workspace));
        if (!opened.IsSuccess)
        {
            Console.Error.WriteLine($"gerris-headless: cannot open workspace '{options.Workspace}': {opened.Error}");
            return 1;
        }

        var session = new McpSession(engine, new McpSessionOptions(opened.Value.Root.Path.Value, options.Profile));
        using var operations = new McpOperations(TimeProvider.System, CompletedOperationRetention);
        var registry = McpToolTable.CreateRegistry(new SecretRedactor([], EnvironmentVariables()));
        await using var server = McpServerFactory.Create(session, registry, Console.OpenStandardInput(), Console.OpenStandardOutput());
        try
        {
            await server.RunAsync(stop.Token).ConfigureAwait(false);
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

/// <summary>The parsed arguments of a serving run.</summary>
public sealed record ServeOptions(string Workspace, McpProfile Profile)
{
    /// <summary>Parses <c>--workspace &lt;path&gt; [--profile &lt;name&gt;] --stdio</c>; false for anything else.</summary>
    public static bool TryParse(string[] args, [NotNullWhen(true)] out ServeOptions? options)
    {
        string? workspace = null;
        var profile = McpProfile.ReadOnly;
        var stdio = false;
        options = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--stdio":
                    stdio = true;
                    break;
                case "--workspace" when i + 1 < args.Length:
                    workspace = args[++i];
                    break;
                case "--profile" when i + 1 < args.Length && TryParseProfile(args[i + 1], out var parsed):
                    profile = parsed;
                    i++;
                    break;
                default:
                    return false;
            }
        }

        if (!stdio || workspace is null)
        {
            return false;
        }

        options = new ServeOptions(workspace, profile);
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
