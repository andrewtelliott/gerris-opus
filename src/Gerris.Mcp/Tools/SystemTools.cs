using System.Text.Json.Serialization;
using Gerris.Core.Events;
using Gerris.Core.Results;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// System and status tool rows (G-278). Every row reports counts, flags and names only: no absolute paths, document
/// text or secret values. Events and diagnostics are bounded by <see cref="McpEvents.MaxBatch"/> and
/// <see cref="McpPaging"/>.
/// </summary>
internal static class SystemTools
{
    private const string NoArguments = """{"type":"object","properties":{},"additionalProperties":false}""";
    private const string PageArguments = """{"type":"object","properties":{"cursor":{"type":"string"}},"additionalProperties":false}""";
    private const string EventsArguments = """{"type":"object","properties":{"afterSequence":{"type":"integer","minimum":0},"maxCount":{"type":"integer","minimum":1,"maximum":500}},"additionalProperties":false}""";

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_editor_status", NoArguments, McpToolAdapters.Sync(GetEditorStatus), SystemToolsJson.Default.EditorStatus),
        new("get_capabilities", NoArguments, McpToolAdapters.Sync(GetCapabilities), SystemToolsJson.Default.Capabilities),
        new("get_memory_usage", NoArguments, McpToolAdapters.Sync(GetMemoryUsage), SystemToolsJson.Default.MemoryUsage),
        new("get_active_services", NoArguments, McpToolAdapters.Sync(GetActiveServices), SystemToolsJson.Default.ServiceList),
        new("get_events", EventsArguments, McpToolAdapters.Sync(GetEvents), SystemToolsJson.Default.EventBatch),
        new("get_service_diagnostics", PageArguments, McpToolAdapters.Sync(GetServiceDiagnostics), SystemToolsJson.Default.DiagnosticPage),
    ];

    private static CallToolResult GetEditorStatus(McpToolCall call) =>
        McpResults.Success(EngineStatus.Editor(call.Session.Engine), SystemToolsJson.Default.EditorStatus);

    private static CallToolResult GetCapabilities(McpToolCall call)
    {
        var granted = call.Session.Scopes;
        var tools = McpToolCatalog.All.Where(tool => McpToolCatalog.IsAllowed(tool.Name, granted)).Select(tool => tool.Name).ToList();
        return McpResults.Success(new Capabilities(call.Session.Profile.ToString(), granted.ToString(), tools), SystemToolsJson.Default.Capabilities);
    }

    private static CallToolResult GetMemoryUsage(McpToolCall call) =>
        McpResults.Success(EngineStatus.Memory(), SystemToolsJson.Default.MemoryUsage);

    private static CallToolResult GetActiveServices(McpToolCall call) =>
        McpResults.Success(new ServiceList(call.Session.Engine.DescribeServices().Select(service => new ServiceInfo(service.Name, service.Implementation)).ToList()), SystemToolsJson.Default.ServiceList);

    private static CallToolResult GetEvents(McpToolCall call)
    {
        var args = call.Bind(SystemToolsJson.Default.EventsArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var batch = McpEvents.Read(call.Session.Engine.Events, args.Value.AfterSequence ?? 0, args.Value.MaxCount ?? McpEvents.MaxBatch);
        if (!batch.IsSuccess)
        {
            return McpResults.Failure(batch.Error);
        }

        var events = batch.Value.Events.Select(item => new EventItem(item.Sequence, item.Timestamp, item.Payload.Kind, item.Payload.Subject)).ToList();
        return McpResults.Success(new EventBatch(events, batch.Value.NextCursor, batch.Value.Lost, batch.Value.OldestRetained, batch.Value.Latest, batch.Value.TimedOut), SystemToolsJson.Default.EventBatch);
    }

    private static CallToolResult GetServiceDiagnostics(McpToolCall call)
    {
        var args = call.Bind(SystemToolsJson.Default.DiagnosticsArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var entries = EngineStatus.Diagnostics(call.Session.Engine).Select(entry => new DiagnosticItem(entry.Source, entry.Property, entry.Message)).ToList();
        var page = McpPaging.Items(entries, "diagnostics", args.Value.Cursor, SystemToolsJson.Default.DiagnosticItem);
        return page.IsSuccess
            ? McpResults.Success(new DiagnosticPage(page.Value.Items, page.Value.NextCursor), SystemToolsJson.Default.DiagnosticPage)
            : McpResults.Failure(page.Error);
    }
}

/// <summary>What this session may do: its host, granted scopes and the tools those scopes allow.</summary>
internal sealed record Capabilities(string Profile, string Scopes, IReadOnlyList<string> Tools);

/// <summary>The engine services that are running, by name and implementation.</summary>
internal sealed record ServiceInfo(string Name, string Implementation);

/// <summary>The services list of <c>get_active_services</c>.</summary>
internal sealed record ServiceList(IReadOnlyList<ServiceInfo> Services);

/// <summary>One engine event as MCP shows it.</summary>
internal sealed record EventItem(long Sequence, DateTimeOffset Timestamp, string Kind, string? Subject);

/// <summary>A batch of events; <c>nextCursor</c> is passed back unchanged to read on.</summary>
internal sealed record EventBatch(IReadOnlyList<EventItem> Events, long NextCursor, bool Lost, long OldestRetained, long Latest, bool TimedOut);

/// <summary>One engine diagnostic, with its message already redacted.</summary>
internal sealed record DiagnosticItem(string Source, string Property, string Message);

/// <summary>One page of diagnostics.</summary>
internal sealed record DiagnosticPage(IReadOnlyList<DiagnosticItem> Items, string? NextCursor);

/// <summary>Arguments of the paged diagnostics tool.</summary>
internal sealed record DiagnosticsArgs(string? Cursor = null);

/// <summary>Arguments of <c>get_events</c>: the cursor to read after and the batch size.</summary>
internal sealed record EventsArgs(long? AfterSequence = null, int? MaxCount = null);

/// <summary>Source-generated JSON contract for the system tools (NativeAOT-safe; unknown members are errors).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(EditorStatus))]
[JsonSerializable(typeof(Capabilities))]
[JsonSerializable(typeof(MemoryUsage))]
[JsonSerializable(typeof(ServiceList))]
[JsonSerializable(typeof(EventBatch))]
[JsonSerializable(typeof(DiagnosticItem))]
[JsonSerializable(typeof(DiagnosticPage))]
[JsonSerializable(typeof(DiagnosticsArgs))]
[JsonSerializable(typeof(EventsArgs))]
internal sealed partial class SystemToolsJson : JsonSerializerContext;
