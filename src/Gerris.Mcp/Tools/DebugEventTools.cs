using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Arguments of <c>wait_for_debug_event</c>: a cursor into the session event stream, a count, and a wait.</summary>
internal sealed class DebugEventWaitArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public long? AfterSequence { get; init; }

    public int? MaxCount { get; init; }

    public int? TimeoutMs { get; init; }
}

/// <summary>Arguments of <c>get_debug_output</c>: the session (defaulting to the UI's active one) and a cursor into its output.</summary>
internal sealed class DebugOutputArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public long? AfterSequence { get; init; }

    public int? MaxEntries { get; init; }
}

/// <summary>One lifecycle transition of a debug session.</summary>
internal sealed record DebugEventItem(long Sequence, DateTimeOffset Timestamp, string SessionId, string State, string Trigger);

/// <summary>A batch of debug session events, with the cursor for the next read.</summary>
internal sealed record DebugEventBatch(IReadOnlyList<DebugEventItem> Events, long NextCursor, bool Lost, long OldestRetained, long Latest, bool TimedOut);

/// <summary>One debugger output entry.</summary>
internal sealed record DebugOutputItem(long Sequence, string Category, string Text, bool Continued, string? Source, long? Line, long? Column);

/// <summary>A page of one session's output, with the cursor for the next read.</summary>
internal sealed record DebugOutputPageResult(IReadOnlyList<DebugOutputItem> Entries, long NextCursor, long MissedEntries, long OldestRetained, long Latest, bool Truncated);

/// <summary>The source-generated JSON contract of the debug event group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DebugEventWaitArgs))]
[JsonSerializable(typeof(DebugOutputArgs))]
[JsonSerializable(typeof(DebugEventItem))]
[JsonSerializable(typeof(DebugEventBatch))]
[JsonSerializable(typeof(DebugOutputItem))]
[JsonSerializable(typeof(DebugOutputPageResult))]
internal sealed partial class DebugEventJsonContext : JsonSerializerContext;

/// <summary>
/// Debug event and output rows (G-264): <c>wait_for_debug_event</c> reads the session lifecycle stream, and
/// <c>get_debug_output</c> reads one session's output history. Both are read-only and bounded.
/// </summary>
internal static class DebugEventTools
{
    private const string WaitSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"afterSequence":{"type":"integer","minimum":0},"maxCount":{"type":"integer","minimum":1,"maximum":500},"timeoutMs":{"type":"integer","minimum":0,"maximum":60000}},"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string OutputSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"afterSequence":{"type":"integer","minimum":0},"maxEntries":{"type":"integer","minimum":1,"maximum":500}},"required":["workspaceId"],"additionalProperties":false}
        """;

    /// <summary>Entries returned by one output read when the caller does not ask for a count.</summary>
    private const int DefaultOutputEntries = 200;

    /// <summary>Most output entries one read may return.</summary>
    private const int MaxOutputEntries = 500;

    /// <summary>Byte cap for one output read, beyond its first entry.</summary>
    private const int MaxOutputBytes = 64 * 1024;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("wait_for_debug_event", WaitSchema, (call, ct) => call.WithWorkspaceAsync(DebugEventJsonContext.Default.DebugEventWaitArgs, (args, _, token) => WaitAsync(call.Session.Engine, args, token), ct), DebugEventJsonContext.Default.DebugEventBatch),
        new("get_debug_output", OutputSchema, McpToolAdapters.Sync(GetOutput), DebugEventJsonContext.Default.DebugOutputPageResult),
    ];

    private static CallToolResult GetOutput(McpToolCall call) =>
        call.WithWorkspace(DebugEventJsonContext.Default.DebugOutputArgs, (args, _) => OutputResult(call.Session.Engine, args));

    private static async ValueTask<CallToolResult> WaitAsync(GerrisEngine engine, DebugEventWaitArgs args, CancellationToken cancellationToken)
    {
        var batch = await McpEvents.WaitAsync(
            engine.Debugging.Events,
            args.AfterSequence ?? 0,
            args.MaxCount ?? McpEvents.MaxBatch,
            TimeSpan.FromMilliseconds(args.TimeoutMs ?? 0),
            cancellationToken).ConfigureAwait(false);
        return McpResults.From(
            batch.Map(page => new DebugEventBatch(
                page.Events.Select(item => new DebugEventItem(item.Sequence, item.Timestamp, item.Payload.SessionId, item.Payload.State.ToString(), item.Payload.Trigger.ToString())).ToList(),
                page.NextCursor,
                page.Lost,
                page.OldestRetained,
                page.Latest,
                page.TimedOut)),
            DebugEventJsonContext.Default.DebugEventBatch);
    }

    private static CallToolResult OutputResult(GerrisEngine engine, DebugOutputArgs args)
    {
        var maxEntries = args.MaxEntries ?? DefaultOutputEntries;
        if (maxEntries is < 1 or > MaxOutputEntries)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, $"maxEntries must be between 1 and {MaxOutputEntries}."));
        }

        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var page = resolved.Value.Session.Output.Read(args.AfterSequence ?? 0, maxEntries, MaxOutputBytes);
        return McpResults.From(
            page.Map(read => new DebugOutputPageResult(
                read.Entries.Select(entry => new DebugOutputItem(entry.Sequence, entry.Category.ToString(), entry.Text, entry.Continued, entry.Source?.Path ?? entry.Source?.Name, entry.Line, entry.Column)).ToList(),
                read.NextCursor,
                read.MissedEntries,
                read.OldestRetained,
                read.Latest,
                read.Truncated)),
            DebugEventJsonContext.Default.DebugOutputPageResult);
    }
}
