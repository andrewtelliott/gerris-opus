using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Tools.Execution;
using Gerris.Tools.Testing;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Operation tool rows (G-278): read the state of a background operation this session started, and cancel it. One id
/// resolves across every kind the session owns: plain operations (<see cref="McpOperations"/>), builds, runs and
/// cleans (<see cref="McpSession.Runs"/>), and test runs (<see cref="McpSession.TestRuns"/>). Any other id, including
/// another session's, answers <c>not_found</c>.
/// </summary>
internal static class OperationTools
{
    private const string IdSchema = """{"type":"object","properties":{"operationId":{"type":"string","description":"Id returned when the operation started."}},"required":["operationId"],"additionalProperties":false}""";

    /// <summary>
    /// Tool rows. Cancellation is gated on the tool that started the operation: a caller who may not call that tool gets
    /// <c>permission_denied</c> and the operation keeps running. Cancelling is idempotent: a run that already ended keeps
    /// its state. A cancelled run reports <c>Cancelled</c> once its process has exited, which can be after the call returns.
    /// </summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_operation_status", IdSchema, McpToolAdapters.Sync(GetStatus), OperationToolsJson.Default.OperationStatusInfo),
        new("cancel_operation", IdSchema, McpToolAdapters.Sync(Cancel), OperationToolsJson.Default.OperationStatusInfo),
    ];

    private static CallToolResult GetStatus(McpToolCall call)
    {
        var args = call.Bind(OperationToolsJson.Default.OperationIdArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var found = Resolve(call.Session, args.Value.OperationId);
        return found.IsSuccess
            ? McpResults.From(found.Value.Snapshot(), OperationToolsJson.Default.OperationStatusInfo)
            : McpResults.Failure(found.Error);
    }

    private static CallToolResult Cancel(McpToolCall call)
    {
        var args = call.Bind(OperationToolsJson.Default.OperationIdArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var found = Resolve(call.Session, args.Value.OperationId);
        if (!found.IsSuccess)
        {
            return McpResults.Failure(found.Error);
        }

        var tracked = found.Value;
        if (!McpToolCatalog.IsAllowed(tracked.Tool, call.Session.Scopes))
        {
            return McpResults.Failure(new OperationError(ErrorCodes.PermissionDenied, $"The caller may not call '{tracked.Tool}', which started this operation."));
        }

        var stopped = tracked.Stop();
        return stopped.IsSuccess
            ? McpResults.From(tracked.Snapshot(), OperationToolsJson.Default.OperationStatusInfo)
            : McpResults.Failure(stopped.Error);
    }

    /// <summary>The session's operation of any kind with <paramref name="id"/>, or <c>not_found</c>.</summary>
    private static OperationResult<Tracked> Resolve(McpSession session, string id)
    {
        var owner = session.Owner;
        var operation = session.Operations.Poll(owner, id);
        if (operation.IsSuccess)
        {
            return OperationResult.Success(new Tracked(
                operation.Value.Tool,
                () => session.Operations.Poll(owner, id).Map(ToInfo),
                () => session.Operations.Cancel(owner, id).Map(_ => default(Unit))));
        }

        var execution = session.Runs.Find(session, id);
        if (execution.IsSuccess)
        {
            var run = execution.Value;
            return OperationResult.Success(new Tracked(
                run.Tool,
                () => OperationResult.Success(ToInfo(id, run)),
                run.Stop));
        }

        var testRun = session.TestRuns.Find(session, id);
        if (testRun.IsSuccess)
        {
            var run = testRun.Value;
            return OperationResult.Success(new Tracked(
                run.Tool,
                () => OperationResult.Success(ToInfo(id, run)),
                run.Stop));
        }

        return OperationResult<Tracked>.Failure(ErrorCodes.NotFound, "No operation with that ID exists for this caller.");
    }

    /// <summary>One resolved operation: the tool that started it, a snapshot, and a stop request.</summary>
    private sealed record Tracked(string Tool, Func<OperationResult<OperationStatusInfo>> Snapshot, Func<OperationResult<Unit>> Stop);

    /// <summary>Maps a plain operation's snapshot to its tool row. The result text is copied; the result object is not retained.</summary>
    private static OperationStatusInfo ToInfo(McpOperationStatus status) =>
        new(status.Id, "operation", status.Tool, status.State.ToString(), ExitCode: null, Error: null, status.Result is { } result
            ? new OperationOutcome(result.IsError ?? false, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "")
            : null);

    /// <summary>Maps a build, run or clean to its tool row. <see cref="OperationStatusInfo.State"/> is the <see cref="ExecutionState"/> name.</summary>
    private static OperationStatusInfo ToInfo(string id, ExecutionTools.OwnedExecution run)
    {
        var snapshot = run.Operation.Snapshot();
        return new OperationStatusInfo(id, run.Kind, run.Tool, snapshot.State.ToString(), snapshot.ExitCode, snapshot.Error?.Message, Result: null);
    }

    /// <summary>Maps a test run to its tool row. <see cref="OperationStatusInfo.Result"/> carries the case counts.</summary>
    private static OperationStatusInfo ToInfo(string id, OwnedTestRun run)
    {
        var snapshot = run.Run.Snapshot();
        return new OperationStatusInfo(
            id,
            "test",
            run.Tool,
            snapshot.Status.ToString(),
            ExitCode: null,
            snapshot.Error,
            new OperationOutcome(snapshot.Status == TestRunStatus.Failed, $"passed {snapshot.Passed}, failed {snapshot.Failed}, skipped {snapshot.Skipped}"));
    }
}

/// <summary>Arguments of <c>get_operation_status</c> and <c>cancel_operation</c>.</summary>
/// <param name="OperationId">Id returned when the operation started.</param>
internal sealed record OperationIdArgs(string OperationId);

/// <summary>
/// Snapshot of one operation. <see cref="Kind"/> is <c>operation</c>, <c>build</c>, <c>run</c>, <c>clean</c> or <c>test</c>.
/// <see cref="State"/> is the state name of that kind (for example <c>Running</c>, <c>Completed</c>, <c>Succeeded</c>,
/// <c>Failed</c>, <c>Cancelled</c>, <c>NoMatch</c>). <see cref="ExitCode"/> is set once a build, run or clean exited on its own.
/// </summary>
/// <param name="Id">The operation id.</param>
/// <param name="Kind">The kind of operation.</param>
/// <param name="Tool">The tool that started the operation.</param>
/// <param name="State">The lifecycle state name of the kind.</param>
/// <param name="ExitCode">The process exit code, when there is one.</param>
/// <param name="Error">The launch or read error, when there is one.</param>
/// <param name="Result">The final result text or test case counts, when there is one.</param>
internal sealed record OperationStatusInfo(string Id, string Kind, string Tool, string State, int? ExitCode, string? Error, OperationOutcome? Result);

/// <summary>The text and error flag of a finished operation's result.</summary>
/// <param name="IsError">True when the result is a tool error or a failed run.</param>
/// <param name="Text">The result's text, bounded by the registry that holds it.</param>
internal sealed record OperationOutcome(bool IsError, string Text);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(OperationIdArgs))]
[JsonSerializable(typeof(OperationStatusInfo))]
[JsonSerializable(typeof(OperationOutcome))]
internal sealed partial class OperationToolsJson : JsonSerializerContext;
