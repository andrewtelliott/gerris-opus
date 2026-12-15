using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>
/// What a caller is allowed to do to the debuggee. Evaluating an expression can call functions and assign
/// variables, so it is never implied: the caller states it with every evaluation.
/// </summary>
public enum EvaluationPermission
{
    /// <summary>The caller may only inspect state; nothing is evaluated.</summary>
    ReadOnly,

    /// <summary>The caller may make the debuggee run code.</summary>
    Execute,
}

/// <summary>DAP <c>EvaluateArguments.context</c>: where the evaluation is used.</summary>
public enum EvaluateContext
{
    Watch,
    Repl,

    /// <summary>Only with the adapter capability <c>supportsEvaluateForHovers</c>.</summary>
    Hover,

    /// <summary>Only with the adapter capability <c>supportsClipboardContext</c>.</summary>
    Clipboard,
    Variables,
}

/// <summary>
/// Body of the DAP <c>evaluate</c> response (Debug Adapter Protocol 1.71 schema, captured 2026-12-14; <c>result</c>
/// and <c>variablesReference</c> are required).
/// </summary>
public sealed record EvaluationResult
{
    public required string Result { get; init; }

    /// <summary>Only reported to clients that announce <c>supportsVariableType</c>.</summary>
    public string? Type { get; init; }

    public VariablePresentationHint? PresentationHint { get; init; }

    /// <summary>
    /// "If `variablesReference` is > 0, the evaluate result is structured and its children can be retrieved by
    /// passing `variablesReference` to the `variables` request as long as execution remains suspended."
    /// </summary>
    public required int VariablesReference { get; init; }

    public int? NamedVariables { get; init; }

    public int? IndexedVariables { get; init; }

    public string? MemoryReference { get; init; }

    /// <summary>Shares the lifetime of <see cref="VariablesReference"/>.</summary>
    public int? ValueLocationReference { get; init; }

    /// <summary>The <see cref="DebugSession.StopGeneration"/> the expression was evaluated in.</summary>
    [JsonIgnore]
    public long Generation { get; init; }

    /// <summary>The children of a structured result (<see cref="VariablesReference"/> &gt; 0), readable in <see cref="Generation"/> only.</summary>
    [JsonIgnore]
    public VariablesHandle Children => new(VariablesReference, Generation);
}

/// <summary>DAP <c>EvaluateArguments</c> (without <c>line</c>/<c>column</c>/<c>source</c> and <c>format</c>).</summary>
internal sealed record EvaluateArguments
{
    public required string Expression { get; init; }

    /// <summary>"If not specified, the expression is evaluated in the global scope."</summary>
    public int? FrameId { get; init; }

    /// <summary><c>watch</c>, <c>repl</c>, <c>hover</c>, <c>clipboard</c> or <c>variables</c>.</summary>
    public required string Context { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(EvaluateArguments))]
[JsonSerializable(typeof(EvaluationResult))]
internal sealed partial class EvaluateJsonContext : JsonSerializerContext;

public sealed partial class DebugSession
{
    private const string EvaluateCommand = "evaluate";

    /// <summary>
    /// DAP <c>evaluate</c> (1.71, captured 2026-12-14): evaluates <paramref name="expression"/> in
    /// <paramref name="frame"/> or, without one, in the global scope. Rejected without contacting the adapter, in
    /// this order, when <paramref name="permission"/> is not <see cref="EvaluationPermission.Execute"/>
    /// (<c>permission_denied</c>, details <c>reason=execution_not_permitted</c>); the expression is empty
    /// (<c>invalid_argument</c>, <c>reason=empty_expression</c>); the session cannot take the request (see
    /// <see cref="RequestAsync"/>; it needs a running or stopped session); the adapter lacks the capability a
    /// <see cref="EvaluateContext.Hover"/> or <see cref="EvaluateContext.Clipboard"/> evaluation depends on
    /// (<c>unsupported</c>, <c>reason=capability_missing</c>); or the frame is from another stop generation
    /// (<c>stale_version</c>, <c>reason=stale_frame</c>). A response without the required members is a
    /// <c>provider_failure</c> (<c>reason=malformed_response</c>). A null <paramref name="timeout"/> uses
    /// <see cref="DebugSessionOptions.RequestTimeout"/>.
    /// </summary>
    public async Task<OperationResult<EvaluationResult>> EvaluateAsync(
        string expression,
        EvaluateContext context,
        EvaluationPermission permission,
        StackFrameHandle? frame = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var contextName = context switch
        {
            EvaluateContext.Watch => "watch",
            EvaluateContext.Repl => "repl",
            EvaluateContext.Hover => "hover",
            EvaluateContext.Clipboard => "clipboard",
            EvaluateContext.Variables => "variables",
            _ => throw new ArgumentOutOfRangeException(nameof(context)),
        };

        // "This value should only be used if the corresponding capability … is true."
        var capability = context switch
        {
            EvaluateContext.Hover => DapCapability.SupportsEvaluateForHovers,
            EvaluateContext.Clipboard => DapCapability.SupportsClipboardContext,
            _ => null,
        };

        // One snapshot: the frame is compared with the stop in which the request is allowed.
        long generation;
        OperationError? rejection;
        lock (_gate)
        {
            generation = StopGeneration;
            rejection = RejectEvaluation(expression, permission) ?? Reject(EvaluateCommand);
            if (rejection is null && capability is not null && !_capabilities.Supports(capability))
            {
                rejection = new OperationError(ErrorCodes.Unsupported, $"The '{Configuration.Type}' debug adapter does not evaluate in the '{contextName}' context (capability {capability}).", new Dictionary<string, string>
                {
                    ["reason"] = "capability_missing",
                    ["command"] = EvaluateCommand,
                    ["capability"] = capability,
                    ["context"] = contextName,
                });
            }

            if (rejection is null && frame is { } scope && scope.StopGeneration != generation)
            {
                rejection = StaleFrame(scope, generation);
            }
        }

        if (rejection is not null)
        {
            return rejection;
        }

        var arguments = new EvaluateArguments { Expression = expression, FrameId = frame?.FrameId, Context = contextName };
        var response = await _connection.RequestAsync(
            EvaluateCommand, arguments, EvaluateJsonContext.Default.EvaluateArguments, timeout ?? _options.RequestTimeout, cancellationToken).ConfigureAwait(false);

        EvaluationResult? body = null;
        if (response.IsSuccess && response.Value.ValueKind == JsonValueKind.Object)
        {
            try
            {
                body = response.Value.Deserialize(EvaluateJsonContext.Default.EvaluationResult);
            }
            catch (JsonException)
            {
                body = null;
            }
        }

        // The REPL is where users assign and call, and the expression may have run even when its answer was not
        // waited for; in other contexts the adapter says so ("hasSideEffects": "the evaluation had side effects").
        if (context == EvaluateContext.Repl
            || (body?.PresentationHint?.Attributes is { } attributes && Array.IndexOf(attributes, "hasSideEffects") >= 0))
        {
            InvalidateVariables();
        }

        if (!response.IsSuccess)
        {
            return response.Error;
        }

        if (body is null)
        {
            return new OperationError(ErrorCodes.ProviderFailure, "The debug adapter's evaluate response does not match the Debug Adapter Protocol.", new Dictionary<string, string>
            {
                ["reason"] = "malformed_response",
                ["command"] = EvaluateCommand,
            });
        }

        return OperationResult.Success(body with { Generation = generation });
    }

    /// <summary>
    /// Why the caller may not make the debuggee run code, or null when it may. Shared with <see cref="WatchList"/>,
    /// which evaluates later on the caller's behalf.
    /// </summary>
    internal static OperationError? DenyExecution(EvaluationPermission permission) =>
        permission == EvaluationPermission.Execute
            ? null
            : new OperationError(ErrorCodes.PermissionDenied, "Evaluating an expression can run code in the debuggee, which needs execution permission.", new Dictionary<string, string>
            {
                ["reason"] = "execution_not_permitted",
                ["command"] = EvaluateCommand,
            });

    /// <summary>Why <paramref name="expression"/> may not be evaluated at all: no execution permission, or nothing to evaluate.</summary>
    internal static OperationError? RejectEvaluation(string expression, EvaluationPermission permission)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (DenyExecution(permission) is { } denied)
        {
            return denied;
        }

        return string.IsNullOrWhiteSpace(expression)
            ? new OperationError(ErrorCodes.InvalidArgument, "The expression to evaluate is empty.", new Dictionary<string, string>
            {
                ["reason"] = "empty_expression",
            })
            : null;
    }
}
