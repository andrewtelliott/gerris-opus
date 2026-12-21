using System.Text.Json.Serialization;
using Gerris.Core.Results;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Operation tool rows (G-278): read the state and result of a background operation this session started, and cancel
/// it. Ids come from <see cref="McpOperations"/> and are owned by the session. An id of another session, an unknown id,
/// and the ids of builds, runs and test runs (which have their own status and stop tools) all answer <c>not_found</c>.
/// </summary>
internal static class OperationTools
{
    private const string IdSchema = """{"type":"object","properties":{"operationId":{"type":"string","description":"Id returned when the operation started."}},"required":["operationId"],"additionalProperties":false}""";

    /// <summary>
    /// Tool rows. Cancellation is also gated on the starting tool: a caller who may not call that tool gets
    /// <c>permission_denied</c> and the operation keeps running.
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

        return McpResults.From(call.Session.Operations.Poll(call.Session.Owner, args.Value.OperationId).Map(ToInfo), OperationToolsJson.Default.OperationStatusInfo);
    }

    private static CallToolResult Cancel(McpToolCall call)
    {
        var args = call.Bind(OperationToolsJson.Default.OperationIdArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var owner = call.Session.Owner;
        var operations = call.Session.Operations;
        var status = operations.Poll(owner, args.Value.OperationId);
        if (!status.IsSuccess)
        {
            return McpResults.Failure(status.Error);
        }

        if (!McpToolCatalog.IsAllowed(status.Value.Tool, call.Session.Scopes))
        {
            return McpResults.Failure(new OperationError(ErrorCodes.PermissionDenied, $"The caller may not call '{status.Value.Tool}', which started this operation."));
        }

        return McpResults.From(operations.Cancel(owner, args.Value.OperationId).Map(ToInfo), OperationToolsJson.Default.OperationStatusInfo);
    }

    /// <summary>Maps a snapshot to its tool row. The text of a result is copied; the result object itself is not retained.</summary>
    private static OperationStatusInfo ToInfo(McpOperationStatus status) =>
        new(status.Id, status.Tool, status.State.ToString(), status.Result is { } result
            ? new OperationOutcome(result.IsError ?? false, result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "")
            : null);
}

/// <summary>Arguments of <c>get_operation_status</c> and <c>cancel_operation</c>.</summary>
/// <param name="OperationId">Id returned when the operation started.</param>
internal sealed record OperationIdArgs(string OperationId);

/// <summary>Snapshot of one operation. <see cref="State"/> is <c>Running</c>, <c>Completed</c>, <c>Failed</c> or <c>Cancelled</c>; <see cref="Result"/> is set once the operation ended with one.</summary>
/// <param name="Id">The operation id.</param>
/// <param name="Tool">The tool that started the operation.</param>
/// <param name="State">The lifecycle state.</param>
/// <param name="Result">The final result, when there is one.</param>
internal sealed record OperationStatusInfo(string Id, string Tool, string State, OperationOutcome? Result);

/// <summary>The text and error flag of a finished operation's result.</summary>
/// <param name="IsError">True when the result is a tool error.</param>
/// <param name="Text">The result's text, bounded by the operation registry.</param>
internal sealed record OperationOutcome(bool IsError, string Text);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(OperationIdArgs))]
[JsonSerializable(typeof(OperationStatusInfo))]
[JsonSerializable(typeof(OperationOutcome))]
internal sealed partial class OperationToolsJson : JsonSerializerContext;
