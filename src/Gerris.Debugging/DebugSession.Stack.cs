using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>
/// Identifies one stack frame of one thread within one stop of the debuggee. DAP frame ids are only valid "in the
/// current suspended state" (<c>ScopesArguments.frameId</c>), so the handle records the
/// <see cref="DebugSession.StopGeneration"/> it was created in and is stale in every other generation.
/// </summary>
public readonly record struct StackFrameHandle(int ThreadId, int FrameId, long StopGeneration);

/// <summary>
/// A DAP <c>StackFrame</c>. <see cref="Line"/> and <see cref="Column"/> (UTF-16 code units) are 1-based, the
/// convention the client declares in <c>initialize</c> (<c>linesStartAt1</c>, <c>columnsStartAt1</c>). They are
/// null when the frame has no <see cref="Source"/> ("`line` is 0 and should be ignored by the client") or the
/// adapter reports 0 for a position it does not know.
/// </summary>
/// <param name="PresentationHint"><c>normal</c>, <c>label</c> (an artificial separator frame) or <c>subtle</c>; null when the adapter gives none.</param>
public sealed record DebugStackFrame(StackFrameHandle Handle, string Name, Source? Source, int? Line, int? Column, string? PresentationHint);

/// <summary>
/// Consecutive frames of one thread's stack, innermost first, starting at index <see cref="StartFrame"/>.
/// </summary>
/// <param name="TotalFrames">
/// For an adapter with <c>supportsDelayedStackTraceLoading</c>: its <c>totalFrames</c>, a hint that may be absent
/// or larger than the stack. Otherwise the whole stack was retrieved and this is its exact size.
/// </param>
/// <param name="HasMore">
/// False at the end of the stack: all frames were requested, the page is shorter than requested ("an indication
/// that the end of the stack has been reached"), or the page reaches <paramref name="TotalFrames"/>.
/// </param>
public sealed record StackTracePage(int StartFrame, IReadOnlyList<DebugStackFrame> Frames, long? TotalFrames, bool HasMore);

/// <summary>
/// A DAP <c>Scope</c> of <see cref="Frame"/>: a named container of variables, readable through
/// <see cref="VariablesReference"/> only in the stop generation of <see cref="Frame"/>.
/// </summary>
/// <param name="Expensive">"The number of variables in this scope is large or expensive to retrieve."</param>
/// <param name="PresentationHint"><c>arguments</c>, <c>locals</c>, <c>registers</c>, <c>returnValue</c> or an adapter-specific value; null for a generic scope such as globals.</param>
public sealed record DebugScope(
    StackFrameHandle Frame,
    string Name,
    int VariablesReference,
    bool Expensive,
    int? NamedVariables,
    int? IndexedVariables,
    string? PresentationHint);

public sealed partial class DebugSession
{
    private const string StackTraceCommand = "stackTrace";
    private const string ScopesCommand = "scopes";

    /// <summary>
    /// DAP <c>stackTrace</c> (1.71, captured 2026-12-14): the frames of <paramref name="threadId"/> from index
    /// <paramref name="startFrame"/>, at most <paramref name="levels"/> of them (0 = all). Only while stopped.
    /// <para>
    /// "If the corresponding capability `supportsDelayedStackTraceLoading` is true, stack frames can be retrieved
    /// in a piecemeal way with the `startFrame` and `levels` arguments"; for any other adapter the whole stack is
    /// requested and the page is cut from it here, so paging behaves the same for both.
    /// </para>
    /// An empty stack and a page past the end are empty pages, not errors.
    /// </summary>
    public async Task<OperationResult<StackTracePage>> StackTraceAsync(
        int threadId,
        int startFrame = 0,
        int levels = 0,
        CancellationToken cancellationToken = default)
    {
        if (startFrame < 0 || levels < 0)
        {
            return new OperationError(ErrorCodes.InvalidArgument, "startFrame and levels must not be negative.", new Dictionary<string, string>
            {
                ["reason"] = "invalid_range",
            });
        }

        // One snapshot: the frames belong to the stop in which the request was allowed.
        long generation;
        bool delayedLoading;
        OperationError? rejection;
        lock (_gate)
        {
            generation = StopGeneration;
            delayedLoading = _capabilities.Supports(DapCapability.SupportsDelayedStackTraceLoading);
            rejection = Reject(StackTraceCommand);
        }

        if (rejection is not null)
        {
            return rejection;
        }

        var arguments = new StackTraceArguments
        {
            ThreadId = threadId,
            StartFrame = delayedLoading && startFrame > 0 ? startFrame : null,
            Levels = delayedLoading && levels > 0 ? levels : null,
        };
        var response = await _connection.RequestAsync(
            StackTraceCommand, arguments, DapStackJsonContext.Default.StackTraceArguments, _options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        if (ReadStackBody(response.Value, DapStackJsonContext.Default.StackTraceResponseBody) is not { } body)
        {
            return MalformedStackResponse(StackTraceCommand);
        }

        var received = body.StackFrames;
        var first = delayedLoading ? 0 : Math.Min(startFrame, received.Length);
        var count = delayedLoading || levels == 0 ? received.Length - first : Math.Min(levels, received.Length - first);
        var frames = new DebugStackFrame[count];
        for (var i = 0; i < count; i++)
        {
            if (received[first + i] is not { } frame)
            {
                return MalformedStackResponse(StackTraceCommand);
            }

            var located = frame.Source is not null;
            frames[i] = new DebugStackFrame(
                new StackFrameHandle(threadId, frame.Id, generation),
                frame.Name,
                frame.Source,
                located ? Position(frame.Line) : null,
                located ? Position(frame.Column) : null,
                frame.PresentationHint);
        }

        long? total = received.Length;
        if (delayedLoading)
        {
            total = body.TotalFrames;
        }

        var hasMore = levels > 0 && count >= levels && (total is null || (long)startFrame + count < total);
        return OperationResult.Success(new StackTracePage(startFrame, frames, total, hasMore));
    }

    /// <summary>
    /// DAP <c>scopes</c> (1.71, captured 2026-12-14): the variable scopes of <paramref name="frame"/>, in the
    /// adapter's order. "The `frameId` must have been obtained in the current suspended state": a handle from
    /// another stop generation is rejected without contacting the adapter (<c>stale_version</c>, details
    /// <c>reason=stale_frame</c>). A frame without scopes yields an empty list.
    /// </summary>
    public async Task<OperationResult<IReadOnlyList<DebugScope>>> ScopesAsync(StackFrameHandle frame, CancellationToken cancellationToken = default)
    {
        OperationError? rejection;
        lock (_gate)
        {
            var current = StopGeneration;
            rejection = frame.StopGeneration != current ? StaleFrame(frame, current) : Reject(ScopesCommand);
        }

        if (rejection is not null)
        {
            return rejection;
        }

        var response = await _connection.RequestAsync(
            ScopesCommand, new ScopesArguments { FrameId = frame.FrameId }, DapStackJsonContext.Default.ScopesArguments, _options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        if (ReadStackBody(response.Value, DapStackJsonContext.Default.ScopesResponseBody) is not { } body)
        {
            return MalformedStackResponse(ScopesCommand);
        }

        var scopes = new DebugScope[body.Scopes.Length];
        for (var i = 0; i < scopes.Length; i++)
        {
            if (body.Scopes[i] is not { } scope)
            {
                return MalformedStackResponse(ScopesCommand);
            }

            scopes[i] = new DebugScope(frame, scope.Name, scope.VariablesReference, scope.Expensive, scope.NamedVariables, scope.IndexedVariables, scope.PresentationHint);
        }

        return OperationResult.Success<IReadOnlyList<DebugScope>>(scopes);
    }

    /// <summary>A 1-based line or column; 0 is how adapters report a position they do not know.</summary>
    private static int? Position(ulong value) => value is >= 1 and <= int.MaxValue ? (int)value : null;

    private static OperationError StaleFrame(StackFrameHandle frame, long currentGeneration) =>
        new(ErrorCodes.StaleVersion, "The stack frame belongs to an earlier stop of the debuggee; retrieve the stack trace again.", new Dictionary<string, string>
        {
            ["reason"] = "stale_frame",
            ["threadId"] = frame.ThreadId.ToString(CultureInfo.InvariantCulture),
            ["frameId"] = frame.FrameId.ToString(CultureInfo.InvariantCulture),
            ["stopGeneration"] = frame.StopGeneration.ToString(CultureInfo.InvariantCulture),
            ["currentStopGeneration"] = currentGeneration.ToString(CultureInfo.InvariantCulture),
        });

    /// <summary>The response body as <typeparamref name="T"/>, or null when it does not match the specification.</summary>
    private static T? ReadStackBody<T>(JsonElement body, JsonTypeInfo<T> type)
        where T : class
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return body.Deserialize(type);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static OperationError MalformedStackResponse(string command) =>
        new(ErrorCodes.ProviderFailure, $"The debug adapter's {command} response does not match the Debug Adapter Protocol.", new Dictionary<string, string>
        {
            ["reason"] = "malformed_response",
            ["command"] = command,
        });
}

// Mirrors of Debug Adapter Protocol 1.71 types (https://microsoft.github.io/debug-adapter-protocol/specification,
// captured 2026-12-14; vendored schema tests/Gerris.Debugging.Tests/Spec/debugAdapterProtocol.json). `required`
// members are the specification's required properties and the unsigned types its uint32/uint64 formats, so a
// message that does not match fails to deserialize. Properties the session does not use are not mirrored.

/// <summary>DAP <c>StackTraceArguments</c> (without <c>format</c>).</summary>
internal sealed record StackTraceArguments
{
    public required int ThreadId { get; init; }

    /// <summary>"The index of the first frame to return; if omitted frames start at 0."</summary>
    public int? StartFrame { get; init; }

    /// <summary>"The maximum number of frames to return. If levels is not specified or 0, all frames are returned."</summary>
    public int? Levels { get; init; }
}

/// <summary>Body of the <c>stackTrace</c> response.</summary>
internal sealed record StackTraceResponseBody
{
    public required DapStackFrame[] StackFrames { get; init; }

    public uint? TotalFrames { get; init; }
}

/// <summary>DAP <c>StackFrame</c>.</summary>
internal sealed record DapStackFrame
{
    public required int Id { get; init; }

    public required string Name { get; init; }

    public Source? Source { get; init; }

    public required ulong Line { get; init; }

    public required ulong Column { get; init; }

    /// <summary><c>normal</c>, <c>label</c> or <c>subtle</c>.</summary>
    public string? PresentationHint { get; init; }
}

/// <summary>DAP <c>ScopesArguments</c>.</summary>
internal sealed record ScopesArguments
{
    public required int FrameId { get; init; }
}

/// <summary>Body of the <c>scopes</c> response.</summary>
internal sealed record ScopesResponseBody
{
    public required DapScope[] Scopes { get; init; }
}

/// <summary>DAP <c>Scope</c>.</summary>
internal sealed record DapScope
{
    public required string Name { get; init; }

    public string? PresentationHint { get; init; }

    public required int VariablesReference { get; init; }

    public int? NamedVariables { get; init; }

    public int? IndexedVariables { get; init; }

    public required bool Expensive { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(StackTraceArguments))]
[JsonSerializable(typeof(StackTraceResponseBody))]
[JsonSerializable(typeof(ScopesArguments))]
[JsonSerializable(typeof(ScopesResponseBody))]
internal sealed partial class DapStackJsonContext : JsonSerializerContext;
