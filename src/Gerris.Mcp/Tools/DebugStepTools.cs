using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Arguments of the execution control rows. <see cref="SessionId"/> defaults to the session the UI shows; <see cref="ThreadId"/> defaults to the session's selected thread.</summary>
internal sealed class DebugControlArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public int? ThreadId { get; init; }
}

/// <summary>Arguments of the thread listing: the session (defaulting as above) and a page cursor.</summary>
internal sealed class DebugThreadsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>One thread of a debug session; <see cref="Selected"/> marks the session's selected thread.</summary>
internal sealed record DebugThreadItem(int Id, string? Name, bool IsStopped, bool Selected);

/// <summary>One page of threads.</summary>
internal sealed record DebugThreadPage(IReadOnlyList<DebugThreadItem> Items, string? NextCursor);

/// <summary>The thread the adapter paused, and the stop sequence that pause produced.</summary>
internal sealed record DebugPauseResult(int ThreadId, long StopSequence);

/// <summary>What a resume (continue or step) resumed.</summary>
internal sealed record DebugResumeResult(int ThreadId, bool AllThreadsContinued, long StopSequence);

/// <summary>The source-generated JSON contract of the execution control group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DebugControlArgs))]
[JsonSerializable(typeof(DebugThreadsArgs))]
[JsonSerializable(typeof(DebugThreadItem))]
[JsonSerializable(typeof(DebugThreadPage))]
[JsonSerializable(typeof(DebugPauseResult))]
[JsonSerializable(typeof(DebugResumeResult))]
internal sealed partial class DebugControlJsonContext : JsonSerializerContext;

/// <summary>
/// Debug execution control rows (G-263): list threads, pause, continue and step. Every operation is rejected by the
/// session when the state does not allow it (<c>invalid_state</c>); the tools do not second-guess that.
/// </summary>
internal static class DebugStepTools
{
    private const string ControlSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"threadId":{"type":"integer"}},"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string ThreadsSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"cursor":{"type":"string"}},"required":["workspaceId"],"additionalProperties":false}
        """;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("list_debug_threads", ThreadsSchema, (call, ct) => call.WithWorkspaceAsync(DebugControlJsonContext.Default.DebugThreadsArgs, (args, _, token) => ThreadsAsync(call.Session.Engine, args, token), ct), DebugControlJsonContext.Default.DebugThreadPage),
        new("pause_execution", ControlSchema, (call, ct) => call.WithWorkspaceAsync(DebugControlJsonContext.Default.DebugControlArgs, (args, _, token) => PauseAsync(call.Session.Engine, args, token), ct), DebugControlJsonContext.Default.DebugPauseResult),
        new("continue_execution", ControlSchema, (call, ct) => call.WithWorkspaceAsync(DebugControlJsonContext.Default.DebugControlArgs, (args, _, token) => ResumeAsync(call.Session.Engine, args, (session, thread, c) => session.ContinueAsync(thread, cancellationToken: c), token), ct), DebugControlJsonContext.Default.DebugResumeResult),
        new("step_into", ControlSchema, (call, ct) => call.WithWorkspaceAsync(DebugControlJsonContext.Default.DebugControlArgs, (args, _, token) => ResumeAsync(call.Session.Engine, args, (session, thread, c) => session.StepInAsync(thread, cancellationToken: c), token), ct), DebugControlJsonContext.Default.DebugResumeResult),
        new("step_over", ControlSchema, (call, ct) => call.WithWorkspaceAsync(DebugControlJsonContext.Default.DebugControlArgs, (args, _, token) => ResumeAsync(call.Session.Engine, args, (session, thread, c) => session.StepOverAsync(thread, cancellationToken: c), token), ct), DebugControlJsonContext.Default.DebugResumeResult),
        new("step_out", ControlSchema, (call, ct) => call.WithWorkspaceAsync(DebugControlJsonContext.Default.DebugControlArgs, (args, _, token) => ResumeAsync(call.Session.Engine, args, (session, thread, c) => session.StepOutAsync(thread, cancellationToken: c), token), ct), DebugControlJsonContext.Default.DebugResumeResult),
    ];

    private static async ValueTask<CallToolResult> ThreadsAsync(GerrisEngine engine, DebugThreadsArgs args, CancellationToken cancellationToken)
    {
        var resolved = Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var session = resolved.Value.Session;
        var threads = await session.ListThreadsAsync(cancellationToken).ConfigureAwait(false);
        if (!threads.IsSuccess)
        {
            return McpResults.Failure(threads.Error);
        }

        var selected = session.SelectedThreadId;
        var items = threads.Value.Select(thread => new DebugThreadItem(thread.Id, thread.Name, thread.IsStopped, thread.Id == selected)).ToList();
        var page = McpPaging.Items(items, DebugInspectTools.Digest(items.Select(item => $"{item.Id}:{item.IsStopped}")), args.Cursor, DebugControlJsonContext.Default.DebugThreadItem);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(new DebugThreadPage(page.Value.Items, page.Value.NextCursor), DebugControlJsonContext.Default.DebugThreadPage);
    }

    private static async ValueTask<CallToolResult> PauseAsync(GerrisEngine engine, DebugControlArgs args, CancellationToken cancellationToken)
    {
        var resolved = Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var paused = await resolved.Value.Session.PauseAsync(args.ThreadId, cancellationToken).ConfigureAwait(false);
        return McpResults.From(paused.Map(pause => new DebugPauseResult(pause.ThreadId, pause.StopSequence)), DebugControlJsonContext.Default.DebugPauseResult);
    }

    private static async ValueTask<CallToolResult> ResumeAsync(
        GerrisEngine engine,
        DebugControlArgs args,
        Func<DebugSession, int?, CancellationToken, Task<OperationResult<DebugResume>>> operation,
        CancellationToken cancellationToken)
    {
        var resolved = Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var resumed = await operation(resolved.Value.Session, args.ThreadId, cancellationToken).ConfigureAwait(false);
        return McpResults.From(resumed.Map(resume => new DebugResumeResult(resume.ThreadId, resume.AllThreadsContinued, resume.StopSequence)), DebugControlJsonContext.Default.DebugResumeResult);
    }

    /// <summary>The named session, or the session the UI shows when none is named.</summary>
    internal static OperationResult<ManagedDebugSession> Resolve(GerrisEngine engine, string? sessionId)
    {
        if (sessionId is not null)
        {
            return engine.Debugging.Get(sessionId);
        }

        return engine.Debugging.Active is { } active
            ? OperationResult.Success(active)
            : OperationResult<ManagedDebugSession>.Failure(ErrorCodes.NotFound, "No debug session is selected: name one with sessionId.");
    }
}
