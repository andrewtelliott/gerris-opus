using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Debugging;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Arguments of <c>get_call_stack</c>. <see cref="SessionId"/> defaults to the session the UI shows; <see cref="ThreadId"/> defaults to the session's selected thread.</summary>
internal sealed class CallStackArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public int? ThreadId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>
/// Arguments of <c>get_stack_frame</c>. A frame is named by its thread, its frame id and the <see cref="StopGeneration"/> it was read in:
/// a frame from an earlier stop is stale and is never answered with values.
/// </summary>
internal sealed class FrameArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required int ThreadId { get; init; }

    public required int FrameId { get; init; }

    public required long StopGeneration { get; init; }
}

/// <summary>Arguments of <c>get_scopes</c>: the frame named as in <see cref="FrameArgs"/>, plus a page cursor.</summary>
internal sealed class ScopesArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required int ThreadId { get; init; }

    public required int FrameId { get; init; }

    public required long StopGeneration { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>One stack frame. <see cref="Path"/> is workspace-relative when the file is inside the workspace, absolute otherwise; it is null without a source.</summary>
internal sealed record DebugFrameItem(int ThreadId, int FrameId, long StopGeneration, string Name, string? Path, int? Line, int? Column, string? PresentationHint);

/// <summary>One page of stack frames, innermost first.</summary>
internal sealed record DebugFramePage(IReadOnlyList<DebugFrameItem> Items, string? NextCursor);

/// <summary>One variable scope of a frame. <see cref="VariablesReference"/> is readable only in <see cref="StopGeneration"/>.</summary>
internal sealed record DebugScopeItem(int ThreadId, int FrameId, long StopGeneration, string Name, int VariablesReference, bool Expensive, int? NamedVariables, int? IndexedVariables, string? PresentationHint);

/// <summary>One page of the scopes of a frame.</summary>
internal sealed record DebugScopePage(IReadOnlyList<DebugScopeItem> Items, string? NextCursor);

/// <summary>The source-generated JSON contract of the stack group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CallStackArgs))]
[JsonSerializable(typeof(FrameArgs))]
[JsonSerializable(typeof(ScopesArgs))]
[JsonSerializable(typeof(DebugFrameItem))]
[JsonSerializable(typeof(DebugFramePage))]
[JsonSerializable(typeof(DebugScopeItem))]
[JsonSerializable(typeof(DebugScopePage))]
internal sealed partial class DebugStackJsonContext : JsonSerializerContext;

/// <summary>Stack rows (G-266): the call stack of a stopped thread, one frame, and a frame's variable scopes. Read only.</summary>
internal static class DebugStackTools
{
    private const string CallStackSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"threadId":{"type":"integer"},"cursor":{"type":"string"}},"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string FrameSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"threadId":{"type":"integer"},"frameId":{"type":"integer"},"stopGeneration":{"type":"integer"}},"required":["workspaceId","threadId","frameId","stopGeneration"],"additionalProperties":false}
        """;

    private const string ScopesSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"threadId":{"type":"integer"},"frameId":{"type":"integer"},"stopGeneration":{"type":"integer"},"cursor":{"type":"string"}},"required":["workspaceId","threadId","frameId","stopGeneration"],"additionalProperties":false}
        """;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_call_stack", CallStackSchema, (call, ct) => call.WithWorkspaceAsync(DebugStackJsonContext.Default.CallStackArgs, (args, workspace, token) => CallStackAsync(call.Session.Engine, workspace, args, token), ct), DebugStackJsonContext.Default.DebugFramePage),
        new("get_stack_frame", FrameSchema, (call, ct) => call.WithWorkspaceAsync(DebugStackJsonContext.Default.FrameArgs, (args, workspace, token) => FrameAsync(call.Session.Engine, workspace, args, token), ct), DebugStackJsonContext.Default.DebugFrameItem),
        new("get_scopes", ScopesSchema, (call, ct) => call.WithWorkspaceAsync(DebugStackJsonContext.Default.ScopesArgs, (args, workspace, token) => ScopesAsync(call.Session.Engine, workspace, args, token), ct), DebugStackJsonContext.Default.DebugScopePage),
    ];

    private static async ValueTask<CallToolResult> CallStackAsync(GerrisEngine engine, Workspace workspace, CallStackArgs args, CancellationToken cancellationToken)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var session = resolved.Value.Session;
        var thread = args.ThreadId ?? session.SelectedThreadId;
        if (thread is null)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, "get_call_stack needs a threadId; the session has no selected thread.", new Dictionary<string, string> { ["reason"] = "thread_required" }));
        }

        var stack = await session.StackTraceAsync(thread.Value, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!stack.IsSuccess)
        {
            return McpResults.Failure(stack.Error);
        }

        var items = stack.Value.Frames.Select(frame => Item(workspace, frame)).ToList();
        var page = McpPaging.Items(items, DebugInspectTools.Digest(items.Select(item => $"{item.ThreadId}:{item.FrameId}:{item.Name}:{item.Path}:{item.Line}")), args.Cursor, DebugStackJsonContext.Default.DebugFrameItem);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(new DebugFramePage(page.Value.Items, page.Value.NextCursor), DebugStackJsonContext.Default.DebugFramePage);
    }

    private static async ValueTask<CallToolResult> FrameAsync(GerrisEngine engine, Workspace workspace, FrameArgs args, CancellationToken cancellationToken)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var session = resolved.Value.Session;
        var handle = new StackFrameHandle(args.ThreadId, args.FrameId, args.StopGeneration);
        if (handle.StopGeneration != session.StopGeneration)
        {
            return McpResults.Failure(Stale(handle));
        }

        var stack = await session.StackTraceAsync(handle.ThreadId, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!stack.IsSuccess)
        {
            return McpResults.Failure(stack.Error);
        }

        var frame = stack.Value.Frames.FirstOrDefault(candidate => candidate.Handle.FrameId == handle.FrameId);
        if (frame is null)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.NotFound, "The thread has no stack frame with that frameId.", new Dictionary<string, string> { ["reason"] = "frame_not_found" }));
        }

        return McpResults.Success(Item(workspace, frame), DebugStackJsonContext.Default.DebugFrameItem);
    }

    private static async ValueTask<CallToolResult> ScopesAsync(GerrisEngine engine, Workspace workspace, ScopesArgs args, CancellationToken cancellationToken)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var handle = new StackFrameHandle(args.ThreadId, args.FrameId, args.StopGeneration);
        var scopes = await resolved.Value.Session.ScopesAsync(handle, cancellationToken).ConfigureAwait(false);
        if (!scopes.IsSuccess)
        {
            return McpResults.Failure(scopes.Error);
        }

        var items = scopes.Value.Select(scope => new DebugScopeItem(scope.Frame.ThreadId, scope.Frame.FrameId, scope.Frame.StopGeneration, scope.Name, scope.VariablesReference, scope.Expensive, scope.NamedVariables, scope.IndexedVariables, scope.PresentationHint)).ToList();
        var page = McpPaging.Items(items, DebugInspectTools.Digest(items.Select(item => $"{item.Name}:{item.VariablesReference}")), args.Cursor, DebugStackJsonContext.Default.DebugScopeItem);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(new DebugScopePage(page.Value.Items, page.Value.NextCursor), DebugStackJsonContext.Default.DebugScopePage);
    }

    private static OperationError Stale(StackFrameHandle frame) =>
        new(ErrorCodes.StaleVersion, "The stack frame belongs to an earlier stop of the debuggee; read the stack again.", new Dictionary<string, string> { ["reason"] = "stale_frame" });

    private static DebugFrameItem Item(Workspace workspace, DebugStackFrame frame)
    {
        var path = frame.Source?.Path;
        return new DebugFrameItem(
            frame.Handle.ThreadId,
            frame.Handle.FrameId,
            frame.Handle.StopGeneration,
            frame.Name,
            path is null ? null : DebugBreakpointTools.RelativeOf(workspace, path),
            frame.Line,
            frame.Column,
            frame.PresentationHint);
    }
}
