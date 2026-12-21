using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Arguments that start a configuration or compound by its name in <c>.gerris/debug.json</c>.</summary>
internal sealed class DebugLaunchArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string ConfigurationName { get; init; }
}

/// <summary>Arguments that name one debug session of the engine.</summary>
internal sealed class DebugSessionIdArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string SessionId { get; init; }
}

/// <summary>The sessions a start created: one for a configuration, one per member for a compound, in member order.</summary>
internal sealed record DebugSessionsStarted(IReadOnlyList<DebugSessionItem> Sessions);

/// <summary>The session a stop ended.</summary>
internal sealed record DebugSessionEnded(string SessionId);

/// <summary>The source-generated JSON contract of the debug lifecycle group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DebugLaunchArgs))]
[JsonSerializable(typeof(DebugSessionIdArgs))]
[JsonSerializable(typeof(DebugSessionsStarted))]
[JsonSerializable(typeof(DebugSessionEnded))]
[JsonSerializable(typeof(DebugSessionItem))]
[JsonSerializable(typeof(string))]
internal sealed partial class DebugSessionJsonContext : JsonSerializerContext;

/// <summary>
/// Debug lifecycle tool rows (G-262): start a configuration or compound, attach, stop and restart a session.
/// Every start goes through the engine's adapter gates (trust, then adapter configuration) before any process runs.
/// </summary>
internal static class DebugSessionTools
{
    private const string LaunchSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"configurationName":{"type":"string"}},"required":["workspaceId","configurationName"],"additionalProperties":false}
        """;

    private const string SessionSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"}},"required":["workspaceId","sessionId"],"additionalProperties":false}
        """;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("start_debugging", LaunchSchema, (call, ct) => call.WithWorkspaceAsync(DebugSessionJsonContext.Default.DebugLaunchArgs, (args, _, token) => StartAsync(call.Session.Engine, args, attach: false, token), ct), DebugSessionJsonContext.Default.DebugSessionsStarted),
        new("attach_debugger", LaunchSchema, (call, ct) => call.WithWorkspaceAsync(DebugSessionJsonContext.Default.DebugLaunchArgs, (args, _, token) => StartAsync(call.Session.Engine, args, attach: true, token), ct), DebugSessionJsonContext.Default.DebugSessionsStarted),
        new("stop_debugging", SessionSchema, (call, ct) => call.WithWorkspaceAsync(DebugSessionJsonContext.Default.DebugSessionIdArgs, (args, _, token) => StopAsync(call.Session.Engine, args, token), ct), DebugSessionJsonContext.Default.DebugSessionEnded),
        new("restart_debugging", SessionSchema, (call, ct) => call.WithWorkspaceAsync(DebugSessionJsonContext.Default.DebugSessionIdArgs, (args, _, token) => RestartAsync(call.Session.Engine, args, token), ct), DebugSessionJsonContext.Default.DebugSessionItem),
    ];

    private static async ValueTask<CallToolResult> StartAsync(GerrisEngine engine, DebugLaunchArgs args, bool attach, CancellationToken cancellationToken)
    {
        var entry = engine.DebugConfigurations.Current.Entries.FirstOrDefault(candidate => candidate.Name == args.ConfigurationName);
        if (entry is null)
        {
            return McpResults.From(OperationResult<DebugSessionsStarted>.Failure(ErrorCodes.NotFound, $"No debug configuration named '{args.ConfigurationName}' is defined in .gerris/debug.json."), DebugSessionJsonContext.Default.DebugSessionsStarted);
        }

        // The workspace gate guarantees an open workspace, and the breakpoint store exists for every open workspace.
        var breakpoints = engine.Breakpoints!;
        if (entry.Compound is { } compound)
        {
            if (attach)
            {
                return McpResults.From(OperationResult<DebugSessionsStarted>.Failure(ErrorCodes.InvalidArgument, $"'{args.ConfigurationName}' is a compound; attach_debugger starts one attach configuration."), DebugSessionJsonContext.Default.DebugSessionsStarted);
            }

            var members = new List<DebugConfiguration>(compound.Configurations.Count);
            foreach (var memberName in compound.Configurations)
            {
                var member = engine.DebugConfigurations.Current.Entries.FirstOrDefault(candidate => candidate.Name == memberName)?.Configuration;
                if (member is null)
                {
                    return McpResults.From(OperationResult<DebugSessionsStarted>.Failure(ErrorCodes.NotFound, $"Compound '{args.ConfigurationName}' names '{memberName}', which is not a configuration."), DebugSessionJsonContext.Default.DebugSessionsStarted);
                }

                members.Add(member);
            }

            var started = await engine.Debugging.StartCompoundAsync(compound, members, breakpoints, cancellationToken).ConfigureAwait(false);
            return McpResults.From(started.Map(sessions => Sessions(engine, sessions)), DebugSessionJsonContext.Default.DebugSessionsStarted);
        }

        var configuration = entry.Configuration!;
        if (attach != (configuration.Request == DebugRequestKind.Attach))
        {
            var message = attach
                ? $"'{args.ConfigurationName}' is a launch configuration; attach_debugger starts an attach configuration."
                : $"'{args.ConfigurationName}' is an attach configuration; use attach_debugger to start it.";
            return McpResults.From(OperationResult<DebugSessionsStarted>.Failure(ErrorCodes.InvalidArgument, message), DebugSessionJsonContext.Default.DebugSessionsStarted);
        }

        var single = await engine.Debugging.StartAsync(configuration, breakpoints, cancellationToken).ConfigureAwait(false);
        return McpResults.From(single.Map(session => Sessions(engine, [session])), DebugSessionJsonContext.Default.DebugSessionsStarted);
    }

    private static async ValueTask<CallToolResult> StopAsync(GerrisEngine engine, DebugSessionIdArgs args, CancellationToken cancellationToken)
    {
        // The stop is not cancellable mid-way: the adapter is asked to end and the result says whether it was.
        var ended = await engine.Debugging.TerminateAsync(args.SessionId).ConfigureAwait(false);
        return McpResults.From(ended.Map(_ => new DebugSessionEnded(args.SessionId)), DebugSessionJsonContext.Default.DebugSessionEnded);
    }

    private static async ValueTask<CallToolResult> RestartAsync(GerrisEngine engine, DebugSessionIdArgs args, CancellationToken cancellationToken)
    {
        var restarted = await engine.Debugging.RestartAsync(args.SessionId, cancellationToken).ConfigureAwait(false);
        return McpResults.From(restarted.Map(session => DebugInspectTools.Describe(session, engine.Debugging.Active?.Id)), DebugSessionJsonContext.Default.DebugSessionItem);
    }

    private static DebugSessionsStarted Sessions(GerrisEngine engine, IEnumerable<ManagedDebugSession> sessions)
    {
        var activeId = engine.Debugging.Active?.Id;
        return new DebugSessionsStarted(sessions.Select(session => DebugInspectTools.Describe(session, activeId)).ToList());
    }
}
