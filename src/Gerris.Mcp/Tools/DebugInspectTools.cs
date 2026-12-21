using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Debug inspection arguments: the configuration and session listing, and the session a call names.</summary>
internal sealed class DebugListArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments that name one debug session of the engine.</summary>
internal sealed class DebugSessionArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string SessionId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>One launch configuration or compound (the store's entries).</summary>
internal sealed record DebugConfigurationItem(string Name, string Kind, string? Type, string? Request);

/// <summary>One page of configurations; <see cref="DiagnosticCount"/> counts the rejected entries in <c>.gerris/debug.json</c>.</summary>
internal sealed record DebugConfigurationPage(IReadOnlyList<DebugConfigurationItem> Items, string? NextCursor, int DiagnosticCount);

/// <summary>One debug session as the engine sees it; <see cref="Active"/> marks the session the UI shows.</summary>
internal sealed record DebugSessionItem(
    string Id,
    string Name,
    string Type,
    string Request,
    string State,
    bool Active,
    long StopGeneration,
    long StopSequence);

/// <summary>One page of debug sessions.</summary>
internal sealed record DebugSessionPage(IReadOnlyList<DebugSessionItem> Items, string? NextCursor);

/// <summary>One page of capability names the session's adapter advertised; a name not listed is unsupported.</summary>
internal sealed record DebugCapabilityPage(IReadOnlyList<string> Items, string? NextCursor);

/// <summary>The source-generated JSON contract of the debug inspection group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DebugListArgs))]
[JsonSerializable(typeof(DebugSessionArgs))]
[JsonSerializable(typeof(DebugConfigurationItem))]
[JsonSerializable(typeof(DebugConfigurationPage))]
[JsonSerializable(typeof(DebugSessionItem))]
[JsonSerializable(typeof(DebugSessionPage))]
[JsonSerializable(typeof(DebugCapabilityPage))]
[JsonSerializable(typeof(string))]
internal sealed partial class DebugInspectJsonContext : JsonSerializerContext;

/// <summary>
/// Debug inspection tool rows (G-261): what is configured and what is running, read without launching anything.
/// Sessions are engine-wide; the workspace argument authorizes the call the same way as every workspace tool.
/// </summary>
internal static class DebugInspectTools
{
    private const string ListSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"cursor":{"type":"string"}},"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string SessionSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"cursor":{"type":"string"}},"required":["workspaceId","sessionId"],"additionalProperties":false}
        """;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("list_debug_configurations", ListSchema, McpToolAdapters.Sync(ListConfigurations), DebugInspectJsonContext.Default.DebugConfigurationPage),
        new("get_debugger_capabilities", SessionSchema, McpToolAdapters.Sync(GetCapabilities), DebugInspectJsonContext.Default.DebugCapabilityPage),
        new("list_debug_sessions", ListSchema, McpToolAdapters.Sync(ListSessions), DebugInspectJsonContext.Default.DebugSessionPage),
        new("get_debug_status", SessionSchema, McpToolAdapters.Sync(GetStatus), DebugInspectJsonContext.Default.DebugSessionItem),
    ];

    private static CallToolResult ListConfigurations(McpToolCall call) =>
        call.WithWorkspace(DebugInspectJsonContext.Default.DebugListArgs, (args, _) => ConfigurationsResult(call.Session.Engine, args));

    private static CallToolResult GetCapabilities(McpToolCall call) =>
        call.WithWorkspace(DebugInspectJsonContext.Default.DebugSessionArgs, (args, _) => CapabilitiesResult(call.Session.Engine, args));

    private static CallToolResult ListSessions(McpToolCall call) =>
        call.WithWorkspace(DebugInspectJsonContext.Default.DebugListArgs, (args, _) => SessionsResult(call.Session.Engine, args));

    private static CallToolResult GetStatus(McpToolCall call) =>
        call.WithWorkspace(DebugInspectJsonContext.Default.DebugSessionArgs, (args, _) => StatusResult(call.Session.Engine, args));

    private static CallToolResult ConfigurationsResult(GerrisEngine engine, DebugListArgs args)
    {
        var current = engine.DebugConfigurations.Current;
        var items = current.Entries.Select(entry => entry.Configuration is { } configuration
            ? new DebugConfigurationItem(entry.Name, "configuration", configuration.Type, configuration.Request.ToString().ToLowerInvariant())
            : new DebugConfigurationItem(entry.Name, "compound", null, null)).ToList();
        var page = McpPaging.Items(items, Digest(items.Select(item => item.Name)), args.Cursor, DebugInspectJsonContext.Default.DebugConfigurationItem);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new DebugConfigurationPage(page.Value.Items, page.Value.NextCursor, current.Diagnostics.Count),
            DebugInspectJsonContext.Default.DebugConfigurationPage);
    }

    private static CallToolResult SessionsResult(GerrisEngine engine, DebugListArgs args)
    {
        var activeId = engine.Debugging.Active?.Id;
        var items = engine.Debugging.List().Select(session => Describe(session, activeId)).ToList();
        var page = McpPaging.Items(items, Digest(items.Select(item => $"{item.Id}:{item.State}")), args.Cursor, DebugInspectJsonContext.Default.DebugSessionItem);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(new DebugSessionPage(page.Value.Items, page.Value.NextCursor), DebugInspectJsonContext.Default.DebugSessionPage);
    }

    private static CallToolResult StatusResult(GerrisEngine engine, DebugSessionArgs args)
    {
        var session = engine.Debugging.Get(args.SessionId);
        return session.IsSuccess
            ? McpResults.Success(Describe(session.Value, engine.Debugging.Active?.Id), DebugInspectJsonContext.Default.DebugSessionItem)
            : McpResults.Failure(session.Error);
    }

    private static CallToolResult CapabilitiesResult(GerrisEngine engine, DebugSessionArgs args)
    {
        var session = engine.Debugging.Get(args.SessionId);
        if (!session.IsSuccess)
        {
            return McpResults.Failure(session.Error);
        }

        // Empty until the adapter has answered initialize: nothing is claimed before the handshake.
        var flags = session.Value.Session.Capabilities.Flags.ToList();
        var page = McpPaging.Items(flags, Digest(flags), args.Cursor, DebugInspectJsonContext.Default.String);
        return page.IsSuccess
            ? McpResults.Success(new DebugCapabilityPage(page.Value.Items, page.Value.NextCursor), DebugInspectJsonContext.Default.DebugCapabilityPage)
            : McpResults.Failure(page.Error);
    }

    internal static DebugSessionItem Describe(ManagedDebugSession session, string? activeId)
    {
        var configuration = session.Session.Configuration;
        return new DebugSessionItem(
            session.Id,
            configuration.Name,
            configuration.Type,
            configuration.Request.ToString().ToLowerInvariant(),
            session.Session.State.ToString(),
            session.Id == activeId,
            session.Session.StopGeneration,
            session.Session.StopSequence);
    }

    /// <summary>A short digest of the listed items: a cursor issued for another listing is stale.</summary>
    internal static string Digest(IEnumerable<string> parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..16];
}
