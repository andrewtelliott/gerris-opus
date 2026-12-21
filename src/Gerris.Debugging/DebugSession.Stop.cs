using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

public sealed partial class DebugSession
{
    /// <summary>Completed once the session is terminated: by the adapter's <c>terminated</c> event or a closed connection.</summary>
    private readonly TaskCompletionSource _terminated = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Ends the debugging of this session, as its ownership decides: a launched debuggee is terminated first, when
    /// the adapter supports the <c>terminate</c> request, and then the session is disconnected, asking the adapter
    /// to terminate the debuggee only when it supports <c>supportTerminateDebuggee</c>; an attached debuggee is left
    /// running (<c>disconnect</c> with <c>terminateDebuggee: false</c>). Every frame and variable reference handed
    /// out so far is invalid from the first request on.
    /// <para>
    /// After an answered <c>terminate</c>, the disconnect waits at most <paramref name="timeout"/> for the adapter's
    /// <c>terminated</c> event (or for its connection to close), and is sent then, or when that wait runs out.
    /// Each request waits at most <paramref name="timeout"/> for its answer, so the release is bounded by three
    /// times that. Requests the state does not allow are not sent. Never throws; the caller releases the adapter
    /// afterwards.
    /// </para>
    /// </summary>
    internal async Task EndDebuggingAsync(TimeSpan timeout)
    {
        InvalidateReferences();
        if (Configuration.Request == DebugRequestKind.Launch && Capabilities.Supports(DapCapability.SupportsTerminateRequest))
        {
            var terminated = await RequestAsync(DapCommands.Terminate, timeout: timeout).ConfigureAwait(false);
            if (terminated.IsSuccess)
            {
                await WaitForTerminatedAsync(timeout).ConfigureAwait(false);
            }
        }

        var arguments = Configuration.Request == DebugRequestKind.Attach
            ? JsonSerializer.SerializeToElement(new DisconnectArguments { TerminateDebuggee = false }, DebugStopJsonContext.Default.DisconnectArguments)
            : Capabilities.Supports(DapCapability.SupportTerminateDebuggee)
                ? JsonSerializer.SerializeToElement(new DisconnectArguments { TerminateDebuggee = true }, DebugStopJsonContext.Default.DisconnectArguments)
                : default;
        await RequestAsync(DapCommands.Disconnect, arguments, timeout).ConfigureAwait(false);
    }

    /// <summary>
    /// The terminate response only acknowledges the request: the debuggee may still be cleaning up until the adapter
    /// reports <c>terminated</c> (or closes), so the disconnect that would kill it waits for that, at most
    /// <paramref name="timeout"/>.
    /// </summary>
    private async Task WaitForTerminatedAsync(TimeSpan timeout)
    {
        using var escalation = new CancellationTokenSource();
        var delay = Task.Delay(timeout, _options.Time, escalation.Token);
        await Task.WhenAny(_terminated.Task, delay).ConfigureAwait(false);
        await escalation.CancelAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Restarts the debuggee in this session with the adapter's <c>restart</c> request, whose arguments are
    /// <paramref name="restarted"/>'s. Only for an adapter with <c>supportsRestartRequest</c>, while the session is
    /// running or stopped (otherwise the request is rejected). References are invalid from the request on. Once the
    /// adapter has answered, the session runs, and if the breakpoint store is in use its complete sets are sent
    /// again. Fails with the adapter's or the request's error.
    /// </summary>
    internal async Task<OperationResult<Unit>> RestartAdapterAsync(DebugConfiguration restarted, CancellationToken cancellationToken)
    {
        InvalidateReferences();
        var arguments = JsonSerializer.SerializeToElement(new RestartArguments { Arguments = restarted.Arguments }, DebugStopJsonContext.Default.RestartArguments);
        var response = await RequestAsync(DapCommands.Restart, arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        // The debuggee was started again and runs, unless the adapter reports a stop (which arrives as an event).
        Apply(DebugSessionTrigger.Resumed);
        if (Store is not null)
        {
            var synced = await SyncBreakpointsAsync(cancellationToken).ConfigureAwait(false);
            if (!synced.IsSuccess)
            {
                return synced.Error;
            }
        }

        return OperationResult.Success();
    }

    /// <summary>The breakpoint store this session follows (<see cref="UseBreakpoints"/>), if any.</summary>
    internal BreakpointStore? Store
    {
        get
        {
            lock (_breakpointGate)
            {
                return _breakpointStore;
            }
        }
    }

    /// <summary>
    /// The enabled breakpoints of <paramref name="store"/> as one <see cref="SourceBreakpoints"/> per file, in the
    /// order the store lists them: what a session starts with to have the store's breakpoints set.
    /// </summary>
    internal static IReadOnlyList<SourceBreakpoints> SourceBreakpointsOf(BreakpointStore store)
    {
        var files = new Dictionary<string, (string Path, List<SourceBreakpoint> Lines)>(StringComparer.Ordinal);
        foreach (var stored in store.List())
        {
            if (!stored.Enabled)
            {
                continue;
            }

            if (!files.TryGetValue(stored.FileKey, out var file))
            {
                file = (stored.Path, []);
                files.Add(stored.FileKey, file);
            }

            file.Lines.Add(new SourceBreakpoint
            {
                Line = stored.Line,
                Condition = stored.Condition,
                HitCondition = stored.HitCondition,
                LogMessage = stored.LogMessage,
            });
        }

        return [.. files.Values.Select(file => new SourceBreakpoints(new Source { Path = file.Path }, file.Lines))];
    }

    /// <summary>
    /// Invalidates every frame and variable reference handed out so far: the stop generation moves on, and the
    /// variables cached for the old generation are dropped.
    /// </summary>
    private void InvalidateReferences()
    {
        lock (_gate)
        {
            _stopGeneration++;
        }

        InvalidateVariables();
    }
}

/// <summary>DAP <c>DisconnectArguments</c> (the fields Gerris sets).</summary>
internal sealed record DisconnectArguments
{
    public required bool TerminateDebuggee { get; init; }
}

/// <summary>DAP <c>RestartArguments</c>: the new launch or attach arguments.</summary>
internal sealed record RestartArguments
{
    public required JsonElement Arguments { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(DisconnectArguments))]
[JsonSerializable(typeof(RestartArguments))]
internal sealed partial class DebugStopJsonContext : JsonSerializerContext;
