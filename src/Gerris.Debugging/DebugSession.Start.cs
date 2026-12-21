using System.Globalization;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>All breakpoints of one source; DAP sets them per source, replacing the previous set.</summary>
public sealed record SourceBreakpoints(Source Source, IReadOnlyList<SourceBreakpoint> Breakpoints);

/// <summary>
/// What the adapter made of one source's breakpoints, in request order; or <see cref="Error"/> (and no breakpoints)
/// when the adapter rejected the request for that source.
/// </summary>
public sealed record SourceBreakpointsResult(Source Source, IReadOnlyList<Breakpoint> Breakpoints, OperationError? Error);

/// <summary>The outcome of a successful start.</summary>
public sealed record DebugSessionStart(DebugAdapterCapabilities Capabilities, IReadOnlyList<SourceBreakpointsResult> Breakpoints);

public sealed partial class DebugSession
{
    /// <summary>
    /// Starts debugging with the sequence the Debug Adapter Protocol 1.71 prescribes (overview "Launch
    /// Sequencing" and the <c>initialized</c> event, captured 2026-12-14):
    /// <list type="number">
    /// <item><c>initialize</c>, and wait for the capabilities.</item>
    /// <item><c>launch</c> or <c>attach</c>. Its response is not awaited yet: the adapter may answer only after
    /// <c>configurationDone</c>, so waiting here would deadlock.</item>
    /// <item>Wait for the adapter's <c>initialized</c> event, whenever it comes after the initialize response.</item>
    /// <item>One <c>setBreakpoints</c> per source; one <c>setFunctionBreakpoints</c> if
    /// <c>supportsFunctionBreakpoints</c>; <c>setExceptionBreakpoints</c> (the filters the adapter marks as default)
    /// if it defines <c>exceptionBreakpointFilters</c> or does not support <c>configurationDone</c>.</item>
    /// <item><c>configurationDone</c> if <c>supportsConfigurationDoneRequest</c>.</item>
    /// <item>The <c>launch</c>/<c>attach</c> response: the session is then running, or stopped if a
    /// <c>stopped</c> event arrived first.</item>
    /// </list>
    /// An adapter rejecting one source's breakpoints does not stop the start; that source's result carries the
    /// error. Any other failure, cancellation or <see cref="DebugSessionOptions.StartTimeout"/> ends the session:
    /// it is <see cref="DebugSessionState.Terminated"/>, its connection is closed and every pending request has
    /// resolved. The adapter rejecting <c>launch</c>/<c>attach</c> fails the start at once with the adapter's
    /// error, whatever step the sequence is waiting for.
    /// <para>
    /// <c>attach</c> sends the configuration's arguments as they are, <see cref="DebugConfiguration.ProcessId"/>
    /// included (DAP defines no attach arguments of its own). An attach also fails at once
    /// (<c>provider_failure</c>, details <c>reason=terminated_during_attach</c>) when debugging ends before the
    /// start has completed, e.g. because the process exited: the adapter may never answer after that.
    /// </para>
    /// </summary>
    public async Task<OperationResult<DebugSessionStart>> StartAsync(
        IReadOnlyList<SourceBreakpoints>? breakpoints = null,
        CancellationToken cancellationToken = default)
    {
        breakpoints ??= Array.Empty<SourceBreakpoints>();
        if (InvalidSources(breakpoints) is { } invalid)
        {
            return invalid;
        }

        var initialized = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!initialized.IsSuccess)
        {
            return initialized.Error;
        }

        using var deadline = new CancellationTokenSource(_options.StartTimeout, _options.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var started = await RunStartSequenceAsync(breakpoints, linked.Token).ConfigureAwait(false);
        if (started.IsSuccess)
        {
            return started;
        }

        var error = started.Error;
        if (error.Code == ErrorCodes.Cancelled && error.Details is null && deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var seconds = _options.StartTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            error = new OperationError(ErrorCodes.Timeout, $"The debug adapter did not finish starting ({Configuration.Command}) within {seconds} s.", new Dictionary<string, string>
            {
                ["reason"] = "start_timeout",
            });
        }

        await _connection.DisposeAsync().ConfigureAwait(false);
        return error;
    }

    private async Task<OperationResult<DebugSessionStart>> RunStartSequenceAsync(IReadOnlyList<SourceBreakpoints> breakpoints, CancellationToken cancellationToken)
    {
        // Completed, with the reason, as soon as the start cannot succeed any more, so that no step keeps waiting
        // for an adapter that has already given up. The first reason wins.
        var failure = new TaskCompletionSource<OperationError>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Configuration.Request != DebugRequestKind.Attach)
        {
            return await ConfigureAndStartAsync(breakpoints, failure, cancellationToken).ConfigureAwait(false);
        }

        // A launched program may run to completion before the adapter answers `launch`, and that start succeeds.
        // An attach that loses its debuggee before the start has completed (the process exited, the adapter gave
        // up) has nothing to debug, and the adapter may never answer the requests that are still open.
        void OnStateChanged(DebugSessionStateChange change)
        {
            if (change.Current == DebugSessionState.Terminated)
            {
                failure.TrySetResult(_connection.CloseReason ?? TerminatedDuringAttach());
            }
        }

        StateChanged += OnStateChanged;
        try
        {
            if (State == DebugSessionState.Terminated)
            {
                // Debugging ended between the initialize response and here: nothing is sent.
                return _connection.CloseReason ?? TerminatedDuringAttach();
            }

            return await ConfigureAndStartAsync(breakpoints, failure, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            StateChanged -= OnStateChanged;
        }
    }

    private async Task<OperationResult<DebugSessionStart>> ConfigureAndStartAsync(
        IReadOnlyList<SourceBreakpoints> breakpoints,
        TaskCompletionSource<OperationError> failure,
        CancellationToken cancellationToken)
    {
        var launch = SendLaunchAsync(failure, cancellationToken);

        // Wake up on the initialized event, on the end of the connection, or when the caller or the deadline cancels.
        using (cancellationToken.UnsafeRegister(static signal => ((TaskCompletionSource)signal!).TrySetResult(), _configurationSignal))
        {
            if (await FailedBeforeAsync(_configurationSignal.Task, failure.Task).ConfigureAwait(false) is { } refused)
            {
                // The adapter refused to launch or attach (or the connection ended) before it accepted configuration.
                return refused;
            }
        }

        bool configurable;
        lock (_gate)
        {
            configurable = _configurable;
        }

        if (!configurable)
        {
            return _connection.CloseReason ?? new OperationError(ErrorCodes.Cancelled, "Starting the debug session was cancelled.");
        }

        var capabilities = Capabilities;
        var results = new List<SourceBreakpointsResult>(breakpoints.Count);
        foreach (var source in breakpoints)
        {
            var setting = SetBreakpointsAsync(source, cancellationToken);
            if (await FailedBeforeAsync(setting, failure.Task).ConfigureAwait(false) is { } failed)
            {
                return failed;
            }

            var set = await setting.ConfigureAwait(false);
            if (set.IsSuccess)
            {
                results.Add(new SourceBreakpointsResult(source.Source, set.Value, null));
            }
            else if (DapErrors.IsAdapterRejection(set.Error))
            {
                results.Add(new SourceBreakpointsResult(source.Source, Array.Empty<Breakpoint>(), set.Error));
            }
            else
            {
                return set.Error;
            }
        }

        if (capabilities.Supports(DapCapability.SupportsFunctionBreakpoints))
        {
            var setting = _connection.RequestAsync(
                "setFunctionBreakpoints",
                new SetFunctionBreakpointsArguments { Breakpoints = [] },
                DapJsonContext.Default.SetFunctionBreakpointsArguments,
                Timeout.InfiniteTimeSpan,
                cancellationToken);
            if (await FailedBeforeAsync(setting, failure.Task).ConfigureAwait(false) is { } failed)
            {
                return failed;
            }

            var functions = await setting.ConfigureAwait(false);
            if (!functions.IsSuccess)
            {
                return functions.Error;
            }
        }

        var configurationDone = capabilities.Supports(DapCapability.SupportsConfigurationDoneRequest);
        if (capabilities.ExceptionBreakpointFilters.Count > 0 || !configurationDone)
        {
            var filters = capabilities.ExceptionBreakpointFilters.Where(f => f.Default == true).Select(f => f.Filter).ToArray();
            var setting = _connection.RequestAsync(
                DapCommands.SetExceptionBreakpoints,
                new SetExceptionBreakpointsArguments { Filters = filters },
                DapJsonContext.Default.SetExceptionBreakpointsArguments,
                Timeout.InfiniteTimeSpan,
                cancellationToken);
            if (await FailedBeforeAsync(setting, failure.Task).ConfigureAwait(false) is { } failed)
            {
                return failed;
            }

            var exceptions = await setting.ConfigureAwait(false);
            if (!exceptions.IsSuccess)
            {
                return exceptions.Error;
            }
        }

        if (configurationDone)
        {
            var finishing = _connection.RequestAsync(DapCommands.ConfigurationDone, default(JsonElement), Timeout.InfiniteTimeSpan, cancellationToken);
            if (await FailedBeforeAsync(finishing, failure.Task).ConfigureAwait(false) is { } failed)
            {
                return failed;
            }

            var done = await finishing.ConfigureAwait(false);
            if (!done.IsSuccess)
            {
                return done.Error;
            }
        }

        if (await FailedBeforeAsync(launch, failure.Task).ConfigureAwait(false) is { } unstarted)
        {
            return unstarted;
        }

        var launched = await launch.ConfigureAwait(false);
        if (!launched.IsSuccess)
        {
            return launched.Error;
        }

        // Messages are handled in order: a failure recorded before the adapter's answer is already visible here.
        if (failure.Task.IsCompleted)
        {
            return await failure.Task.ConfigureAwait(false);
        }

        BreakpointStore? store;
        lock (_breakpointGate)
        {
            store = _breakpointStore;
        }

        if (store is not null)
        {
            RecordStartBreakpoints(store, results);
        }

        return OperationResult.Success(new DebugSessionStart(Capabilities, results));
    }

    /// <summary>Sends <c>launch</c>/<c>attach</c>. Its failure, whatever the reason, is the failure of the start.</summary>
    private async Task<OperationResult<JsonElement>> SendLaunchAsync(TaskCompletionSource<OperationError> failure, CancellationToken cancellationToken)
    {
        var response = await _connection.RequestAsync(
            Configuration.Command, Configuration.Arguments, Timeout.InfiniteTimeSpan, cancellationToken, OnLaunchResponse).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            failure.TrySetResult(response.Error);
        }

        return response;
    }

    /// <summary>Waits for one step of the start; returns the reason when the start failed before the step completed.</summary>
    private static async Task<OperationError?> FailedBeforeAsync(Task step, Task<OperationError> failure) =>
        await Task.WhenAny(failure, step).ConfigureAwait(false) == failure ? await failure.ConfigureAwait(false) : null;

    private OperationError TerminatedDuringAttach()
    {
        var details = new Dictionary<string, string>
        {
            ["reason"] = "terminated_during_attach",
            ["command"] = DapCommands.Attach,
        };
        if (Configuration.ProcessId is not { } processId)
        {
            return new OperationError(ErrorCodes.ProviderFailure, "The debug adapter ended debugging before the attach had completed.", details);
        }

        var id = processId.ToString(CultureInfo.InvariantCulture);
        details["processId"] = id;
        return new OperationError(ErrorCodes.ProviderFailure, $"The debug adapter ended debugging before the attach to process {id} had completed.", details);
    }

    /// <summary>Runs on the read loop: the session is started before any later message is handled.</summary>
    private void OnLaunchResponse(OperationResult<JsonElement> response)
    {
        if (response.IsSuccess)
        {
            Apply(DebugSessionTrigger.Started);
        }
    }

    private async Task<OperationResult<IReadOnlyList<Breakpoint>>> SetBreakpointsAsync(SourceBreakpoints breakpoints, CancellationToken cancellationToken)
    {
        var arguments = new SetBreakpointsArguments { Source = breakpoints.Source, Breakpoints = [.. breakpoints.Breakpoints] };
        var response = await _connection.RequestAsync(
            "setBreakpoints", arguments, DapJsonContext.Default.SetBreakpointsArguments, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        // "The array elements are in the same order as the elements of the `breakpoints` … array in the arguments."
        BreakpointsResponseBody? body = null;
        try
        {
            if (response.Value.ValueKind == JsonValueKind.Object)
            {
                body = response.Value.Deserialize(DapJsonContext.Default.BreakpointsResponseBody);
            }
        }
        catch (JsonException)
        {
            body = null;
        }

        if (body is null || body.Breakpoints.Length != breakpoints.Breakpoints.Count)
        {
            return new OperationError(ErrorCodes.ProviderFailure, $"The debug adapter's setBreakpoints response does not describe the {breakpoints.Breakpoints.Count} requested breakpoint(s).", new Dictionary<string, string>
            {
                ["reason"] = "malformed_response",
                ["command"] = "setBreakpoints",
            });
        }

        return OperationResult.Success<IReadOnlyList<Breakpoint>>(body.Breakpoints);
    }

    /// <summary>
    /// DAP <c>SetBreakpointsArguments.source</c>: "either `source.path` or `source.sourceReference` must be
    /// specified"; and one request carries all breakpoints of a source, so a source may appear only once.
    /// </summary>
    private static OperationError? InvalidSources(IReadOnlyList<SourceBreakpoints> breakpoints)
    {
        var seen = new HashSet<(string? Path, int Reference)>();
        foreach (var source in breakpoints)
        {
            var reference = source.Source.SourceReference ?? 0;
            var path = reference > 0 ? null : source.Source.Path;
            if (reference <= 0 && string.IsNullOrEmpty(path))
            {
                return new OperationError(ErrorCodes.InvalidArgument, "A breakpoint source needs a path or a positive sourceReference.", new Dictionary<string, string>
                {
                    ["reason"] = "invalid_source",
                });
            }

            if (!seen.Add((path, reference)))
            {
                return new OperationError(ErrorCodes.InvalidArgument, $"Breakpoints for '{path ?? reference.ToString(CultureInfo.InvariantCulture)}' are listed more than once; DAP sets all breakpoints of a source in one request.", new Dictionary<string, string>
                {
                    ["reason"] = "duplicate_source",
                });
            }
        }

        return null;
    }
}
