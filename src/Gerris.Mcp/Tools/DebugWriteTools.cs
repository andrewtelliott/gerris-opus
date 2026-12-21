using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging;
using Gerris.Engine;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Arguments of <c>set_variable_value</c>: assigns <see cref="Value"/> to the variable <see cref="Name"/> inside the container named by
/// <see cref="VariablesReference"/> and the <see cref="StopGeneration"/> it was read in. A container from an earlier stop is stale and is refused.
/// </summary>
internal sealed class SetVariableValueArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required int VariablesReference { get; init; }

    public required long StopGeneration { get; init; }

    public required string Name { get; init; }

    public required string Value { get; init; }
}

/// <summary>
/// Arguments of <c>set_expression_value</c>: evaluates <see cref="Value"/> and assigns it to the assignable <see cref="Expression"/>. Without a
/// frame the expression is resolved in the global scope; with one, <see cref="FrameId"/> and <see cref="StopGeneration"/> go together and name
/// the frame of that stop.
/// </summary>
internal sealed class SetExpressionValueArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? SessionId { get; init; }

    public required string Expression { get; init; }

    public required string Value { get; init; }

    public int? FrameId { get; init; }

    public long? StopGeneration { get; init; }
}

/// <summary>
/// What the adapter now holds for the assigned variable. <see cref="VariablesReference"/> 0 means no children; otherwise the children are
/// readable only in <see cref="StopGeneration"/>.
/// </summary>
internal sealed record DebugSetValueItem(string Value, string? Type, int VariablesReference, long StopGeneration, int? NamedVariables, int? IndexedVariables);

/// <summary>The source-generated JSON contract of the write group (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SetVariableValueArgs))]
[JsonSerializable(typeof(SetExpressionValueArgs))]
[JsonSerializable(typeof(DebugSetValueItem))]
internal sealed partial class DebugWriteJsonContext : JsonSerializerContext;

/// <summary>Variable write rows (G-268): assign a variable or an assignable expression in the debuggee. Both need the Execute scope.</summary>
internal static class DebugWriteTools
{
    private const string SetVariableSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"variablesReference":{"type":"integer"},"stopGeneration":{"type":"integer"},"name":{"type":"string"},"value":{"type":"string"}},"required":["workspaceId","variablesReference","stopGeneration","name","value"],"additionalProperties":false}
        """;

    private const string SetExpressionSchema = """
        {"type":"object","properties":{"workspaceId":{"type":"string"},"sessionId":{"type":"string"},"expression":{"type":"string"},"value":{"type":"string"},"frameId":{"type":"integer"},"stopGeneration":{"type":"integer"}},"required":["workspaceId","expression","value"],"additionalProperties":false}
        """;

    /// <summary>The rows this group registers.</summary>
    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("set_variable_value", SetVariableSchema, (call, ct) => call.WithWorkspaceAsync(DebugWriteJsonContext.Default.SetVariableValueArgs, (args, workspace, token) => SetVariableAsync(call.Session.Engine, args, token), ct), DebugWriteJsonContext.Default.DebugSetValueItem),
        new("set_expression_value", SetExpressionSchema, (call, ct) => call.WithWorkspaceAsync(DebugWriteJsonContext.Default.SetExpressionValueArgs, (args, workspace, token) => SetExpressionAsync(call.Session.Engine, args, token), ct), DebugWriteJsonContext.Default.DebugSetValueItem),
    ];

    private static async ValueTask<CallToolResult> SetVariableAsync(GerrisEngine engine, SetVariableValueArgs args, CancellationToken cancellationToken)
    {
        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var parent = new VariablesHandle(args.VariablesReference, args.StopGeneration);
        var result = await resolved.Value.Session.SetVariableAsync(parent, args.Name, args.Value, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? McpResults.Success(Item(result.Value), DebugWriteJsonContext.Default.DebugSetValueItem)
            : McpResults.Failure(result.Error);
    }

    private static async ValueTask<CallToolResult> SetExpressionAsync(GerrisEngine engine, SetExpressionValueArgs args, CancellationToken cancellationToken)
    {
        if (args.FrameId.HasValue != args.StopGeneration.HasValue)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, "frameId and stopGeneration go together: give both to assign in a frame, or neither for the global scope.", new Dictionary<string, string> { ["reason"] = "frame_pair_incomplete" }));
        }

        var resolved = DebugStepTools.Resolve(engine, args.SessionId);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        var result = await resolved.Value.Session.SetExpressionAsync(args.Expression, args.Value, args.FrameId, args.StopGeneration ?? 0, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? McpResults.Success(Item(result.Value), DebugWriteJsonContext.Default.DebugSetValueItem)
            : McpResults.Failure(result.Error);
    }

    private static DebugSetValueItem Item(SetVariableResult result) =>
        new(result.Value, result.Type, result.Children?.Reference ?? 0, result.Children?.Generation ?? 0, result.NamedVariables, result.IndexedVariables);
}
