using System.Text.Json.Serialization;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Arguments of <c>evaluate_expression</c>. Without a frame the expression is evaluated in the global scope; with one,
/// <see cref="ThreadId"/>, <see cref="FrameId"/> and <see cref="StopGeneration"/> go together and name the frame of that stop.
/// </summary>
internal sealed class EvaluateArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required string Expression { get; init; }

    public int? ThreadId { get; init; }

    public int? FrameId { get; init; }

    public long? StopGeneration { get; init; }
}

/// <summary>Arguments of <c>add_watch</c>: the expression is evaluated at every stop of the session, and by <c>get_watch_values</c>.</summary>
internal sealed class AddWatchArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required string Expression { get; init; }
}

/// <summary>Arguments of <c>remove_watch</c>: <see cref="WatchId"/> is the id <c>add_watch</c> returned.</summary>
internal sealed class RemoveWatchArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required int WatchId { get; init; }
}

/// <summary>Arguments of <c>get_watch_values</c>: a page of the session's watches after a fresh evaluation of all of them.</summary>
internal sealed class GetWatchValuesArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>
/// The result of an evaluation. <see cref="VariablesReference"/> 0 means no children; otherwise the children are readable
/// with <c>get_variable_children</c> in <see cref="StopGeneration"/>.
/// </summary>
internal sealed record DebugEvaluationItem(string Result, string? Type, int VariablesReference, long StopGeneration, int? NamedVariables, int? IndexedVariables);

/// <summary>
/// One watch: its last successful value (<see cref="Result"/>, kept when a later evaluation fails) and the outcome of the
/// latest evaluation (<see cref="ErrorCode"/> and <see cref="ErrorMessage"/> when it failed). <see cref="StopGeneration"/>
/// is the stop the value belongs to; null when the watch was never evaluated.
/// </summary>
internal sealed record DebugWatchItem(
    int WatchId,
    string Expression,
    string? Result,
    string? Type,
    int? VariablesReference,
    long? StopGeneration,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>A page of watches; <see cref="NextCursor"/> is null on the last page.</summary>
internal sealed record DebugWatchPage(IReadOnlyList<DebugWatchItem> Items, string? NextCursor);

/// <summary>The source-generated JSON contract of the expression group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(EvaluateArgs))]
[JsonSerializable(typeof(AddWatchArgs))]
[JsonSerializable(typeof(RemoveWatchArgs))]
[JsonSerializable(typeof(GetWatchValuesArgs))]
[JsonSerializable(typeof(DebugEvaluationItem))]
[JsonSerializable(typeof(DebugWatchItem))]
[JsonSerializable(typeof(DebugWatchPage))]
internal sealed partial class DebugExpressionJsonContext : JsonSerializerContext;

/// <summary>
/// Expression and watch rows (G-269). Evaluating runs code in the debuggee, so <c>evaluate_expression</c>,
/// <c>add_watch</c> and <c>get_watch_values</c> need the Execute scope, and every evaluation also needs a trusted workspace.
/// <c>remove_watch</c> only forgets an expression and needs the Debug scope.
/// </summary>
internal static class DebugExpressionTools
{
    private const string EvaluateSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"expression":{"type":"string"},"threadId":{"type":"integer"},"frameId":{"type":"integer"},"stopGeneration":{"type":"integer"}},"required":["workspaceId","expression"],"additionalProperties":false}
        """;

    private const string AddWatchSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"expression":{"type":"string"}},"required":["workspaceId","expression"],"additionalProperties":false}
        """;

    private const string RemoveWatchSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"watchId":{"type":"integer"}},"required":["workspaceId","watchId"],"additionalProperties":false}
        """;

    private const string GetWatchValuesSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"cursor":{"type":"string"}},"required":["workspaceId"],"additionalProperties":false}
        """;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("evaluate_expression", EvaluateSchema, (call, ct) => call.WithWorkspaceAsync(DebugExpressionJsonContext.Default.EvaluateArgs, (args, workspace, token) => EvaluateAsync(call.Session.Engine, workspace.Root, args, token), ct), DebugExpressionJsonContext.Default.DebugEvaluationItem),
        new("add_watch", AddWatchSchema, (call, ct) => call.WithWorkspaceAsync(DebugExpressionJsonContext.Default.AddWatchArgs, (args, _, _) => ValueTask.FromResult(AddWatch(call.Session.Engine, args)), ct), DebugExpressionJsonContext.Default.DebugWatchItem),
        new("remove_watch", RemoveWatchSchema, (call, ct) => call.WithWorkspaceAsync(DebugExpressionJsonContext.Default.RemoveWatchArgs, (args, _, _) => ValueTask.FromResult(RemoveWatch(call.Session.Engine, args)), ct), DebugExpressionJsonContext.Default.DebugWatchItem),
        new("get_watch_values", GetWatchValuesSchema, (call, ct) => call.WithWorkspaceAsync(DebugExpressionJsonContext.Default.GetWatchValuesArgs, (args, _, token) => GetWatchValuesAsync(call.Session.Engine, args, token), ct), DebugExpressionJsonContext.Default.DebugWatchPage),
    ];

    private static async ValueTask<CallToolResult> EvaluateAsync(GerrisEngine engine, WorkspaceRoot root, EvaluateArgs args, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(args.Expression))
        {
            return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, "evaluate_expression needs an expression.", new Dictionary<string, string> { ["reason"] = "empty_expression" }));
        }

        var frame = FrameOf(args);
        if (!frame.IsSuccess)
        {
            return McpResults.Failure(frame.Error);
        }

        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var result = await resolved.Value.Session.EvaluateAsync(args.Expression, EvaluateContext.Repl, PermissionOf(engine, root), frame.Value, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? McpResults.Success(Item(result.Value), DebugExpressionJsonContext.Default.DebugEvaluationItem)
            : McpResults.Failure(result.Error);
    }

    private static CallToolResult AddWatch(GerrisEngine engine, AddWatchArgs args)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        return McpResults.From(resolved.Value.Watches.Add(args.Expression).Map(watch => WatchItem(watch)), DebugExpressionJsonContext.Default.DebugWatchItem);
    }

    private static CallToolResult RemoveWatch(GerrisEngine engine, RemoveWatchArgs args)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        return McpResults.From(resolved.Value.Watches.Remove(args.WatchId).Map(watch => WatchItem(watch)), DebugExpressionJsonContext.Default.DebugWatchItem);
    }

    private static async ValueTask<CallToolResult> GetWatchValuesAsync(GerrisEngine engine, GetWatchValuesArgs args, CancellationToken cancellationToken)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        // The watches are evaluated in the frame the list currently has (the selected one, or the top frame of the stop).
        var watches = resolved.Value.Watches;
        var refreshed = await watches.RefreshAsync(watches.Frame, cancellationToken).ConfigureAwait(false);
        if (!refreshed.IsSuccess)
        {
            return McpResults.Failure(refreshed.Error);
        }

        var items = refreshed.Value.Select(watch => WatchItem(watch)).ToArray();
        var page = McpPaging.Items(
            items,
            DebugInspectTools.Digest(items.Select(item => $"{item.WatchId}:{item.Expression}:{item.Result}:{item.StopGeneration}:{item.ErrorCode}")),
            args.Cursor,
            DebugExpressionJsonContext.Default.DebugWatchItem);
        return page.IsSuccess
            ? McpResults.Success(new DebugWatchPage(page.Value.Items, page.Value.NextCursor), DebugExpressionJsonContext.Default.DebugWatchPage)
            : McpResults.Failure(page.Error);
    }

    /// <summary>The frame an expression is evaluated in, or null for the global scope. The three frame arguments go together.</summary>
    private static OperationResult<StackFrameHandle?> FrameOf(EvaluateArgs args)
    {
        if (args.ThreadId is null && args.FrameId is null && args.StopGeneration is null)
        {
            return OperationResult.Success<StackFrameHandle?>(null);
        }

        if (args.ThreadId is null || args.FrameId is null || args.StopGeneration is null)
        {
            return OperationResult<StackFrameHandle?>.Failure(ErrorCodes.InvalidArgument, "threadId, frameId and stopGeneration go together: give all three to evaluate in a frame, or none for the global scope.", new Dictionary<string, string> { ["reason"] = "frame_incomplete" });
        }

        return OperationResult.Success<StackFrameHandle?>(new StackFrameHandle(args.ThreadId.Value, args.FrameId.Value, args.StopGeneration.Value));
    }

    /// <summary>Execute only while the workspace is trusted; otherwise the evaluation is refused before anything is sent.</summary>
    private static EvaluationPermission PermissionOf(GerrisEngine engine, WorkspaceRoot root) =>
        engine.IsTrusted(root) ? EvaluationPermission.Execute : EvaluationPermission.ReadOnly;

    private static DebugEvaluationItem Item(EvaluationResult result) =>
        new(result.Result, result.Type, result.VariablesReference, result.Generation, result.NamedVariables, result.IndexedVariables);

    private static DebugWatchItem WatchItem(Watch watch) =>
        new(
            watch.Id,
            watch.Expression,
            watch.Value?.Result,
            watch.Value?.Type,
            watch.Value?.VariablesReference,
            watch.Generation,
            watch.Error?.Code,
            watch.Error?.Message);
}
