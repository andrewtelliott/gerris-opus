using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>
/// What one debug session made of an enabled breakpoint of the <see cref="BreakpointStore"/>.
/// <list type="bullet">
/// <item><see cref="Adapter"/> set: the adapter's answer (verified or not, its actual line, message and id).</item>
/// <item><see cref="Error"/> set: the breakpoint is not set in the adapter. <c>unsupported</c> (details
/// <c>reason=capability_missing</c>, <c>capability</c>) when it needs a condition, hit condition or log message the
/// adapter cannot honor; otherwise why the adapter's answer for its source is missing.</item>
/// <item>Neither: the adapter reported that it removed the breakpoint (<c>breakpoint</c> event).</item>
/// </list>
/// The store keeps the breakpoint as requested in every case.
/// </summary>
public sealed record SessionBreakpoint(StoredBreakpoint Requested, Breakpoint? Adapter, OperationError? Error)
{
    /// <summary>True when the adapter could set the breakpoint (not necessarily at the requested line).</summary>
    public bool Verified => Adapter is { Verified: true };

    /// <summary>The line the adapter placed the breakpoint at, or the requested line when it named none.</summary>
    public int Line => Adapter?.Line ?? Requested.Line;
}

/// <summary>
/// An exception filter to enable: the <c>filter</c> ID of one of the adapter's
/// <see cref="DebugAdapterCapabilities.ExceptionBreakpointFilters"/>, optionally with a condition.
/// </summary>
public sealed record ExceptionFilterSelection(string FilterId, string? Condition = null);

/// <summary>An enabled exception filter and what the adapter reported for it (null when it reported nothing).</summary>
public sealed record SessionExceptionBreakpoint(ExceptionFilterSelection Selection, Breakpoint? Adapter);

public sealed partial class DebugSession
{
    /// <summary>Upper bound of the adapter-created breakpoints (<c>breakpoint</c> events with reason <c>new</c>) kept.</summary>
    internal const int MaxAdapterBreakpoints = 1024;

    private const string SetBreakpointsCommand = "setBreakpoints";

    private readonly object _breakpointGate = new();
    private readonly SortedDictionary<string, SourceSync> _sources = new(StringComparer.Ordinal);
    private readonly Queue<SourceSync> _dirtySources = new();
    private readonly List<Breakpoint> _adapterBreakpoints = [];
    private SessionExceptionBreakpoint[] _exceptionBreakpoints = [];
    private BreakpointStore? _breakpointStore;
    private Task _breakpointPump = Task.CompletedTask;
    private bool _breakpointPumpRunning;

    /// <summary>The <see cref="BreakpointFeatures"/> of the last capabilities change seen; -1 before the first.</summary>
    private int _breakpointFeatures = -1;

    /// <summary>
    /// Raised after <see cref="Breakpoints"/>, <see cref="AdapterBreakpoints"/> or <see cref="ExceptionBreakpoints"/>
    /// changed. Handlers run on the session's message loop or its breakpoint synchronization and must not block.
    /// </summary>
    public event Action? BreakpointsChanged;

    /// <summary>
    /// The state of every enabled store breakpoint this session has handled, by file and requested line. A
    /// breakpoint added to the store appears once the adapter has answered for its source.
    /// </summary>
    public IReadOnlyList<SessionBreakpoint> Breakpoints
    {
        get
        {
            lock (_breakpointGate)
            {
                var count = 0;
                foreach (var source in _sources.Values)
                {
                    count += source.Statuses.Length;
                }

                var all = new SessionBreakpoint[count];
                var index = 0;
                foreach (var source in _sources.Values)
                {
                    source.Statuses.CopyTo(all, index);
                    index += source.Statuses.Length;
                }

                return all;
            }
        }
    }

    /// <summary>
    /// Breakpoints the adapter created on its own (<c>breakpoint</c> events with reason <c>new</c>, e.g. set from
    /// the debug console), kept up to date by later events. They are not part of the store.
    /// </summary>
    public IReadOnlyList<Breakpoint> AdapterBreakpoints
    {
        get
        {
            lock (_breakpointGate)
            {
                return [.. _adapterBreakpoints];
            }
        }
    }

    /// <summary>The exception filters last accepted by the adapter through <see cref="SetExceptionBreakpointsAsync"/>.</summary>
    public IReadOnlyList<SessionExceptionBreakpoint> ExceptionBreakpoints
    {
        get
        {
            lock (_breakpointGate)
            {
                return _exceptionBreakpoints;
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="store"/> the source of this session's breakpoints; call once, before starting. From
    /// the adapter's <c>initialized</c> event on, every change of the store sends the complete enabled set of the
    /// changed file (<c>setBreakpoints</c> replaces a source's breakpoints), one request at a time: changes made
    /// while a request is in flight are sent together afterwards. <see cref="SyncBreakpointsAsync"/> sends the
    /// breakpoints that were in the store before. The session stops following the store when it terminates.
    /// </summary>
    /// <exception cref="InvalidOperationException">The session already has a store.</exception>
    public void UseBreakpoints(BreakpointStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        lock (_breakpointGate)
        {
            if (_breakpointStore is not null)
            {
                throw new InvalidOperationException("The debug session already has a breakpoint store.");
            }

            _breakpointStore = store;
        }

        // Subscribed first, so a termination at any point from here on unsubscribes from the store, which outlives
        // the session.
        StateChanged += OnStateChangedForBreakpoints;
        CapabilitiesChanged += OnCapabilitiesChangedForBreakpoints;
        store.Changed += OnStoreChanged;
        if (State == DebugSessionState.Terminated)
        {
            store.Changed -= OnStoreChanged;
        }
    }

    /// <summary>
    /// Sends every source's complete enabled breakpoint set (and clears sources that no longer have one) and
    /// waits for the adapter's answers. This is the configuration step between the <c>initialized</c> event and
    /// <c>configurationDone</c>; later changes of the store are sent without it.
    /// <para>
    /// Succeeds with <see cref="Breakpoints"/> when the adapter answered for every source, including answers that
    /// reject one source's breakpoints or leave them unverified (see <see cref="SessionBreakpoint"/>). Fails with
    /// <c>invalid_state</c> (details <c>reason=no_breakpoint_store</c>, or as <see cref="RequestAsync"/> reports
    /// for <c>setBreakpoints</c>), <c>cancelled</c> (the requests still run), or the first source's
    /// <c>timeout</c>, connection or <c>provider_failure</c> (<c>reason=malformed_response</c>) error.
    /// </para>
    /// </summary>
    public Task<OperationResult<IReadOnlyList<SessionBreakpoint>>> SyncBreakpointsAsync(CancellationToken cancellationToken = default)
    {
        BreakpointStore? store;
        lock (_breakpointGate)
        {
            store = _breakpointStore;
        }

        if (store is null)
        {
            return Failed(InvalidState("no_breakpoint_store", "The debug session has no breakpoint store."));
        }

        if (Reject(SetBreakpointsCommand) is { } rejection)
        {
            return Failed(rejection);
        }

        var stored = store.List();
        Task pump;
        lock (_breakpointGate)
        {
            foreach (var source in _sources.Values)
            {
                MarkDirty(source);
            }

            string? fileKey = null;
            foreach (var breakpoint in stored)
            {
                if (!string.Equals(breakpoint.FileKey, fileKey, StringComparison.Ordinal))
                {
                    fileKey = breakpoint.FileKey;
                    MarkDirty(fileKey, breakpoint.Path);
                }
            }

            pump = EnsureBreakpointPump();
        }

        return SettleBreakpointsAsync(pump, cancellationToken);

        static Task<OperationResult<IReadOnlyList<SessionBreakpoint>>> Failed(OperationError error) =>
            Task.FromResult(OperationResult<IReadOnlyList<SessionBreakpoint>>.Failure(error));
    }

    /// <summary>
    /// Waits until the store changes made so far have been sent and answered, then reports like
    /// <see cref="SyncBreakpointsAsync"/>. Sends nothing by itself.
    /// </summary>
    public Task<OperationResult<IReadOnlyList<SessionBreakpoint>>> WaitForBreakpointSyncAsync(CancellationToken cancellationToken = default)
    {
        Task pump;
        lock (_breakpointGate)
        {
            pump = _breakpointPump;
        }

        return SettleBreakpointsAsync(pump, cancellationToken);
    }

    /// <summary>
    /// Replaces the enabled exception filters (<c>setExceptionBreakpoints</c>): filters without a condition are
    /// sent as <c>filters</c>, those with one as <c>filterOptions</c>. Nothing is sent, and the previous selection
    /// stays, when the request is not possible: <c>unsupported</c> when the adapter advertises no
    /// <c>exceptionBreakpointFilters</c> (<c>reason=capability_missing</c>), when a condition is given without
    /// <c>supportsExceptionFilterOptions</c> (<c>reason=capability_missing</c>) or for a filter that does not set
    /// <c>supportsCondition</c> (<c>reason=condition_unsupported</c>); <c>invalid_argument</c> for a filter ID the
    /// adapter did not advertise (<c>reason=unknown_filter</c>) or one listed twice (<c>reason=duplicate_filter</c>).
    /// </summary>
    public async Task<OperationResult<IReadOnlyList<SessionExceptionBreakpoint>>> SetExceptionBreakpointsAsync(
        IReadOnlyList<ExceptionFilterSelection> filters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        if (Reject(DapCommands.SetExceptionBreakpoints) is { } rejection)
        {
            return rejection;
        }

        var capabilities = Capabilities;
        var plain = new List<string>(filters.Count);
        var conditional = new List<ExceptionFilterOptions>();
        var statuses = new SessionExceptionBreakpoint[filters.Count];

        // Position in `statuses` of each element of the response: "the returned array must start with `filters`
        // information first, followed by `filterOptions` information".
        var plainSlots = new List<int>(filters.Count);
        var conditionalSlots = new List<int>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < filters.Count; i++)
        {
            var selection = filters[i];
            var advertised = capabilities.ExceptionBreakpointFilters.FirstOrDefault(f => string.Equals(f.Filter, selection.FilterId, StringComparison.Ordinal));
            if (advertised is null)
            {
                return ExceptionFilterError(ErrorCodes.InvalidArgument, "unknown_filter", selection, $"The '{Configuration.Type}' debug adapter has no exception filter '{selection.FilterId}'.");
            }

            if (!seen.Add(selection.FilterId))
            {
                return ExceptionFilterError(ErrorCodes.InvalidArgument, "duplicate_filter", selection, $"Exception filter '{selection.FilterId}' is listed more than once.");
            }

            statuses[i] = new SessionExceptionBreakpoint(selection, null);
            if (string.IsNullOrWhiteSpace(selection.Condition))
            {
                plain.Add(selection.FilterId);
                plainSlots.Add(i);
            }
            else if (!capabilities.Supports(DapCapability.SupportsExceptionFilterOptions))
            {
                return new OperationError(ErrorCodes.Unsupported, $"The '{Configuration.Type}' debug adapter does not support conditions on exception filters (capability {DapCapability.SupportsExceptionFilterOptions}).", new Dictionary<string, string>
                {
                    ["reason"] = "capability_missing",
                    ["command"] = DapCommands.SetExceptionBreakpoints,
                    ["capability"] = DapCapability.SupportsExceptionFilterOptions,
                    ["filter"] = selection.FilterId,
                });
            }
            else if (advertised.SupportsCondition != true)
            {
                // ExceptionBreakpointsFilter.supportsCondition: "If false or missing, a condition can not be set."
                return ExceptionFilterError(ErrorCodes.Unsupported, "condition_unsupported", selection, $"Exception filter '{selection.FilterId}' does not take a condition.");
            }
            else
            {
                conditional.Add(new ExceptionFilterOptions { FilterId = selection.FilterId, Condition = selection.Condition });
                conditionalSlots.Add(i);
            }
        }

        plainSlots.AddRange(conditionalSlots);
        var arguments = new ExceptionBreakpointsArguments
        {
            Filters = [.. plain],
            FilterOptions = conditional.Count > 0 ? conditional.ToArray() : null,
        };
        var response = await _connection.RequestAsync(
            DapCommands.SetExceptionBreakpoints,
            arguments,
            BreakpointJsonContext.Default.ExceptionBreakpointsArguments,
            _options.RequestTimeout,
            cancellationToken,
            answer => OnExceptionBreakpointsResponse(statuses, plainSlots, answer)).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        return OperationResult.Success<IReadOnlyList<SessionExceptionBreakpoint>>(statuses);
    }

    private static OperationError ExceptionFilterError(string code, string reason, ExceptionFilterSelection selection, string message) =>
        new(code, message, new Dictionary<string, string>
        {
            ["reason"] = reason,
            ["filter"] = selection.FilterId,
        });

    /// <summary>Runs on the read loop, so the adapter's IDs are known before a later <c>breakpoint</c> event is handled.</summary>
    private void OnExceptionBreakpointsResponse(SessionExceptionBreakpoint[] statuses, List<int> slots, OperationResult<JsonElement> response)
    {
        if (!response.IsSuccess)
        {
            return;
        }

        // The response body is optional; adapters that describe the filters return one Breakpoint per filter.
        Breakpoint[]? reported = null;
        if (response.Value.ValueKind == JsonValueKind.Object)
        {
            try
            {
                reported = response.Value.Deserialize(BreakpointJsonContext.Default.ExceptionBreakpointsResponseBody)?.Breakpoints;
            }
            catch (JsonException)
            {
                reported = null;
            }
        }

        if (reported is not null && reported.Length == slots.Count)
        {
            for (var i = 0; i < slots.Count; i++)
            {
                statuses[slots[i]] = statuses[slots[i]] with { Adapter = reported[i] };
            }
        }

        lock (_breakpointGate)
        {
            _exceptionBreakpoints = statuses;
        }

        BreakpointsChanged?.Invoke();
    }

    private void OnStoreChanged(BreakpointStoreChange change)
    {
        // Runs inside the store's lock: only note the file; the request is built and sent by the pump.
        lock (_breakpointGate)
        {
            MarkDirty(change.Breakpoint.FileKey, change.Breakpoint.Path);
            EnsureBreakpointPump();
        }
    }

    private void OnStateChangedForBreakpoints(DebugSessionStateChange change)
    {
        if (change.Current == DebugSessionState.Terminated && _breakpointStore is { } store)
        {
            store.Changed -= OnStoreChanged;
        }
    }

    /// <summary>
    /// A breakpoint held back for a missing capability is sent once a <c>capabilities</c> event reports the
    /// capability (and held back when it is withdrawn).
    /// </summary>
    private void OnCapabilitiesChangedForBreakpoints(DebugAdapterCapabilities capabilities)
    {
        var features = BreakpointFeatures(capabilities);
        lock (_breakpointGate)
        {
            _breakpointFeatures = features;
            var affected = false;
            foreach (var source in _sources.Values)
            {
                if (source.Conditional && source.Features != features)
                {
                    MarkDirty(source);
                    affected = true;
                }
            }

            // Sources still waiting for the start sequence's first synchronization are not sent early.
            if (affected)
            {
                EnsureBreakpointPump();
            }
        }
    }

    /// <summary>
    /// Records the start sequence's <c>setBreakpoints</c> answers as the statuses a sync pass would record, without a
    /// second request. Each result's breakpoints are in the order the store's enabled breakpoints were sent.
    /// </summary>
    internal void RecordStartBreakpoints(BreakpointStore store, IReadOnlyList<SourceBreakpointsResult> results)
    {
        var capabilities = Capabilities;
        foreach (var result in results)
        {
            if (result.Source.Path is not { } path)
            {
                continue;
            }

            var stored = store.InFile(path);
            if (stored.Count == 0)
            {
                continue;
            }

            var (requested, slots, statuses, conditional) = PrepareSource(stored, capabilities);
            var fileKey = stored[0].FileKey;
            long revision;
            SourceSync source;
            lock (_breakpointGate)
            {
                if (!_sources.TryGetValue(fileKey, out source!))
                {
                    source = new SourceSync(fileKey, stored[0].Path);
                    _sources.Add(fileKey, source);
                }

                revision = ++source.Revision;
                source.Conditional = conditional;
                source.Features = BreakpointFeatures(capabilities);
                source.Path = stored[0].Path;
                source.AdapterMayHold |= requested.Count > 0;
            }

            ApplyStatuses(source, revision, statuses.ToArray(), slots, result.Error is null ? result.Breakpoints.ToArray() : null, result.Error, fromAdapter: true);
        }
    }

    private void MarkDirty(string fileKey, string path)
    {
        if (!_sources.TryGetValue(fileKey, out var source))
        {
            source = new SourceSync(fileKey, path);
            _sources.Add(fileKey, source);
        }

        MarkDirty(source);
    }

    private void MarkDirty(SourceSync source)
    {
        if (!source.Dirty)
        {
            source.Dirty = true;
            _dirtySources.Enqueue(source);
        }
    }

    /// <summary>Starts the pump when there is work and none is running; returns the latest pump. Call with the lock held.</summary>
    private Task EnsureBreakpointPump()
    {
        if (!_breakpointPumpRunning && _dirtySources.Count > 0)
        {
            _breakpointPumpRunning = true;
            _breakpointPump = Task.Run(PumpBreakpointsAsync);
        }

        return _breakpointPump;
    }

    /// <summary>
    /// Sends the dirty sources one after the other, so a source never has two requests in flight and the last
    /// request for a source carries the store's latest state. Stops, keeping the sources dirty, while the session
    /// cannot take <c>setBreakpoints</c> (before <c>initialized</c>, after termination).
    /// </summary>
    private async Task PumpBreakpointsAsync()
    {
        try
        {
            while (true)
            {
                var rejection = Reject(SetBreakpointsCommand);
                SourceSync? source;
                BreakpointStore store;
                lock (_breakpointGate)
                {
                    if (rejection is not null || !_dirtySources.TryDequeue(out source))
                    {
                        _breakpointPumpRunning = false;
                        return;
                    }

                    source.Dirty = false;
                    store = _breakpointStore!;
                }

                await SendSourceBreakpointsAsync(store, source).ConfigureAwait(false);
            }
        }
        catch
        {
            // A BreakpointsChanged handler failed: later changes must still be able to start a pump.
            lock (_breakpointGate)
            {
                _breakpointPumpRunning = false;
            }

            throw;
        }
    }

    private async Task SendSourceBreakpointsAsync(BreakpointStore store, SourceSync source)
    {
        var capabilities = Capabilities;
        var stored = store.WithFileKey(source.FileKey);
        var (requested, slots, statuses, conditional) = PrepareSource(stored, capabilities);
        var pending = statuses.ToArray();
        long revision;
        string path;
        bool send;
        lock (_breakpointGate)
        {
            revision = ++source.Revision;
            source.Conditional = conditional;
            source.Features = BreakpointFeatures(capabilities);
            if (conditional && _breakpointFeatures >= 0 && _breakpointFeatures != source.Features)
            {
                // The capabilities changed after this pass read them: decide again with the new ones.
                MarkDirty(source);
            }

            if (stored.Count > 0)
            {
                source.Path = stored[0].Path;
            }

            path = source.Path;

            // An empty set is only sent to clear what an earlier request may have left in the adapter.
            send = requested.Count > 0 || source.AdapterMayHold;
            if (requested.Count > 0)
            {
                source.AdapterMayHold = true;
            }

            if (!send)
            {
                source.Statuses = pending;
                source.Failure = null;
                Forget(source);
            }
        }

        if (!send)
        {
            BreakpointsChanged?.Invoke();
            return;
        }

        var arguments = new SetBreakpointsArguments { Source = new Source { Path = path }, Breakpoints = [.. requested] };
        var response = await _connection.RequestAsync(
            SetBreakpointsCommand,
            arguments,
            DapJsonContext.Default.SetBreakpointsArguments,
            _options.RequestTimeout,
            CancellationToken.None,
            answer => ApplySourceResponse(source, revision, pending, slots, answer, fromAdapter: true)).ConfigureAwait(false);
        if (!response.IsSuccess && !DapErrors.IsAdapterRejection(response.Error))
        {
            // Timed out or the connection ended: the adapter did not answer, so the hook has not run.
            ApplySourceResponse(source, revision, pending, slots, response, fromAdapter: false);
        }
    }

    /// <summary>
    /// Records the outcome of one <c>setBreakpoints</c> request. Adapter answers arrive here on the read loop, so
    /// the breakpoint IDs are known before a later <c>breakpoint</c> event is handled. An answer to a request that
    /// a newer request for the source has replaced is ignored, and a local failure never overrides the adapter's
    /// answer to the same request.
    /// </summary>
    private void ApplySourceResponse(SourceSync source, long revision, SessionBreakpoint[] statuses, List<int> slots, OperationResult<JsonElement> response, bool fromAdapter)
    {
        // "The array elements are in the same order as the elements of the `breakpoints` … array in the arguments."
        ApplyStatuses(source, revision, statuses, slots, response.IsSuccess ? ReadBreakpoints(response.Value) : null, response.Error, fromAdapter);
    }

    /// <summary>
    /// Records what the adapter (<paramref name="reported"/>, in request order) or a local failure (<paramref name="error"/>)
    /// made of one request's slots. A reply whose count does not match the request is a malformed response.
    /// </summary>
    private void ApplyStatuses(SourceSync source, long revision, SessionBreakpoint[] statuses, List<int> slots, Breakpoint[]? reported, OperationError? error, bool fromAdapter)
    {
        if (error is null && (reported is null || reported.Length != slots.Count))
        {
            reported = null;
            error = new OperationError(ErrorCodes.ProviderFailure, $"The debug adapter's setBreakpoints response does not describe the {slots.Count.ToString(CultureInfo.InvariantCulture)} requested breakpoint(s).", new Dictionary<string, string>
            {
                ["reason"] = "malformed_response",
                ["command"] = SetBreakpointsCommand,
            });
        }

        lock (_breakpointGate)
        {
            if (source.Revision != revision || (!fromAdapter && source.AnsweredRevision == revision))
            {
                return;
            }

            if (fromAdapter)
            {
                source.AnsweredRevision = revision;
            }

            for (var i = 0; i < slots.Count; i++)
            {
                statuses[slots[i]] = statuses[slots[i]] with { Adapter = reported?[i], Error = error };
            }

            source.Statuses = statuses;
            source.Failure = error is not null && !DapErrors.IsAdapterRejection(error) ? error : null;
            if (error is null && slots.Count == 0)
            {
                source.AdapterMayHold = false;
            }

            Forget(source);
        }

        BreakpointsChanged?.Invoke();
    }

    /// <summary>
    /// The request for one source's stored breakpoints: the enabled, supported ones as <c>requested</c> (in order),
    /// their status slots, every enabled breakpoint's status, and whether any has a condition.
    /// </summary>
    private (List<SourceBreakpoint> Requested, List<int> Slots, List<SessionBreakpoint> Statuses, bool Conditional) PrepareSource(
        IReadOnlyList<StoredBreakpoint> stored, DebugAdapterCapabilities capabilities)
    {
        var statuses = new List<SessionBreakpoint>(stored.Count);
        var requested = new List<SourceBreakpoint>(stored.Count);

        // Position in `statuses` of each requested breakpoint: the response is in request order.
        var slots = new List<int>(stored.Count);
        var conditional = false;
        foreach (var breakpoint in stored)
        {
            if (!breakpoint.Enabled)
            {
                continue;
            }

            conditional |= breakpoint.Condition is not null || breakpoint.HitCondition is not null || breakpoint.LogMessage is not null;
            var unsupported = UnsupportedBreakpoint(breakpoint, capabilities);
            if (unsupported is null)
            {
                slots.Add(statuses.Count);
                requested.Add(new SourceBreakpoint
                {
                    Line = breakpoint.Line,
                    Condition = breakpoint.Condition,
                    HitCondition = breakpoint.HitCondition,
                    LogMessage = breakpoint.LogMessage,
                });
            }

            // Never sent without its condition: the breakpoint would stop (or not log) where the user did not ask.
            statuses.Add(new SessionBreakpoint(breakpoint, null, unsupported));
        }

        return (requested, slots, statuses, conditional);
    }

    /// <summary>Drops a source that has no breakpoints here or in the adapter. Call with the lock held.</summary>
    private void Forget(SourceSync source)
    {
        if (!source.Dirty && !source.AdapterMayHold && source.Statuses.Length == 0)
        {
            _sources.Remove(source.FileKey);
        }
    }

    private async Task<OperationResult<IReadOnlyList<SessionBreakpoint>>> SettleBreakpointsAsync(Task pump, CancellationToken cancellationToken)
    {
        try
        {
            await pump.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new OperationError(ErrorCodes.Cancelled, "Waiting for the debug adapter to take the breakpoints was cancelled.");
        }

        if (_connection.CloseReason is { } closed)
        {
            return closed;
        }

        if (Reject(SetBreakpointsCommand) is { } rejection)
        {
            return rejection;
        }

        lock (_breakpointGate)
        {
            foreach (var source in _sources.Values)
            {
                if (source.Failure is { } failure)
                {
                    return failure;
                }
            }
        }

        return OperationResult.Success(Breakpoints);
    }

    /// <summary>
    /// Applies a <c>breakpoint</c> event: "The `id` attribute is used to find the target breakpoint, the other
    /// attributes are used as the new values." <c>changed</c> replaces the adapter's description of a known
    /// breakpoint; <c>removed</c> drops it (a store breakpoint stays in the store, without an adapter result);
    /// <c>new</c> adds an adapter-created breakpoint. Events without an ID or for unknown IDs change nothing. The
    /// store is never changed: "clients should continue to use the breakpoint's original properties when updating
    /// a source's breakpoints".
    /// </summary>
    private void OnBreakpointEvent(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("reason", out var reasonElement) || reasonElement.ValueKind != JsonValueKind.String
            || !body.TryGetProperty("breakpoint", out var element) || element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number
            || !idElement.TryGetInt32(out var id))
        {
            return;
        }

        var reason = reasonElement.GetString();
        Breakpoint? reported = null;
        if (reason is "changed" or "new")
        {
            try
            {
                reported = element.Deserialize(BreakpointJsonContext.Default.Breakpoint);
            }
            catch (JsonException)
            {
                return;
            }

            if (reported is null)
            {
                return;
            }
        }
        else if (reason != "removed")
        {
            return;
        }

        bool applied;
        lock (_breakpointGate)
        {
            applied = ReplaceAdapterBreakpoint(id, reported, reason == "new");
        }

        if (applied)
        {
            BreakpointsChanged?.Invoke();
        }
    }

    /// <summary>Sets what the adapter reports for the breakpoint with <paramref name="id"/> (null: removed). Call with the lock held.</summary>
    private bool ReplaceAdapterBreakpoint(int id, Breakpoint? reported, bool add)
    {
        foreach (var source in _sources.Values)
        {
            var statuses = source.Statuses;
            for (var i = 0; i < statuses.Length; i++)
            {
                if (statuses[i].Adapter?.Id == id)
                {
                    statuses[i] = statuses[i] with { Adapter = reported };
                    return true;
                }
            }
        }

        var exceptions = _exceptionBreakpoints;
        for (var i = 0; i < exceptions.Length; i++)
        {
            if (exceptions[i].Adapter?.Id == id)
            {
                // Copied: the array was handed out by ExceptionBreakpoints.
                exceptions = [.. exceptions];
                exceptions[i] = exceptions[i] with { Adapter = reported };
                _exceptionBreakpoints = exceptions;
                return true;
            }
        }

        for (var i = 0; i < _adapterBreakpoints.Count; i++)
        {
            if (_adapterBreakpoints[i].Id == id)
            {
                if (reported is null)
                {
                    _adapterBreakpoints.RemoveAt(i);
                }
                else
                {
                    _adapterBreakpoints[i] = reported;
                }

                return true;
            }
        }

        if (add && reported is not null && _adapterBreakpoints.Count < MaxAdapterBreakpoints)
        {
            _adapterBreakpoints.Add(reported);
            return true;
        }

        return false;
    }

    /// <summary>
    /// SourceBreakpoint <c>condition</c>, <c>hitCondition</c> and <c>logMessage</c> are each "only honored by a
    /// debug adapter if the corresponding capability … is true": without it the adapter would set a plain
    /// breakpoint, so the breakpoint is held back with this error instead.
    /// </summary>
    private OperationError? UnsupportedBreakpoint(StoredBreakpoint breakpoint, DebugAdapterCapabilities capabilities)
    {
        var capability =
            breakpoint.Condition is not null && !capabilities.Supports(DapCapability.SupportsConditionalBreakpoints) ? DapCapability.SupportsConditionalBreakpoints
            : breakpoint.HitCondition is not null && !capabilities.Supports(DapCapability.SupportsHitConditionalBreakpoints) ? DapCapability.SupportsHitConditionalBreakpoints
            : breakpoint.LogMessage is not null && !capabilities.Supports(DapCapability.SupportsLogPoints) ? DapCapability.SupportsLogPoints
            : null;
        if (capability is null)
        {
            return null;
        }

        var line = breakpoint.Line.ToString(CultureInfo.InvariantCulture);
        return new OperationError(ErrorCodes.Unsupported, $"The '{Configuration.Type}' debug adapter cannot honor the breakpoint at {breakpoint.Path}:{line} (capability {capability}), so it was not set.", new Dictionary<string, string>
        {
            ["reason"] = "capability_missing",
            ["command"] = SetBreakpointsCommand,
            ["capability"] = capability,
        });
    }

    /// <summary>The capabilities that decide which breakpoints can be sent, as a bit set.</summary>
    private static int BreakpointFeatures(DebugAdapterCapabilities capabilities) =>
        (capabilities.Supports(DapCapability.SupportsConditionalBreakpoints) ? 1 : 0)
        | (capabilities.Supports(DapCapability.SupportsHitConditionalBreakpoints) ? 2 : 0)
        | (capabilities.Supports(DapCapability.SupportsLogPoints) ? 4 : 0);

    private static Breakpoint[]? ReadBreakpoints(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return body.Deserialize(DapJsonContext.Default.BreakpointsResponseBody)?.Breakpoints;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>One source file's synchronization state; every member is guarded by the breakpoint lock.</summary>
    private sealed class SourceSync(string fileKey, string path)
    {
        public string FileKey { get; } = fileKey;

        /// <summary>The path sent as <c>source.path</c>: the store's spelling.</summary>
        public string Path { get; set; } = path;

        /// <summary>The enabled breakpoints of the last request (or of the last pass that needed none), in line order.</summary>
        public SessionBreakpoint[] Statuses { get; set; } = [];

        /// <summary>Why the last request got no usable answer (not an adapter rejection); null otherwise.</summary>
        public OperationError? Failure { get; set; }

        /// <summary>Counts the passes over this source; identifies the request an answer belongs to.</summary>
        public long Revision { get; set; }

        /// <summary>The <see cref="Revision"/> the adapter last answered.</summary>
        public long AnsweredRevision { get; set; }

        /// <summary>Waiting in the dirty queue.</summary>
        public bool Dirty { get; set; }

        /// <summary>A non-empty set was sent and no empty set has been acknowledged since.</summary>
        public bool AdapterMayHold { get; set; }

        /// <summary>Some enabled breakpoint has a condition, hit condition or log message.</summary>
        public bool Conditional { get; set; }

        /// <summary>The <see cref="BreakpointFeatures"/> the last pass decided with.</summary>
        public int Features { get; set; }
    }
}

/// <summary>DAP <c>ExceptionFilterOptions</c> (without <c>mode</c>).</summary>
internal sealed record ExceptionFilterOptions
{
    public required string FilterId { get; init; }

    public string? Condition { get; init; }
}

/// <summary>DAP <c>SetExceptionBreakpointsArguments</c> with <c>filterOptions</c> (without <c>exceptionOptions</c>).</summary>
internal sealed record ExceptionBreakpointsArguments
{
    public required string[] Filters { get; init; }

    public ExceptionFilterOptions[]? FilterOptions { get; init; }
}

/// <summary>Body of the <c>setExceptionBreakpoints</c> response; both the body and its array are optional.</summary>
internal sealed record ExceptionBreakpointsResponseBody
{
    public Breakpoint[]? Breakpoints { get; init; }
}

// Mirrors of Debug Adapter Protocol 1.71 types (vendored schema tests/Gerris.Debugging.Tests/Spec/debugAdapterProtocol.json,
// captured 2026-12-14), with the same options as DapJsonContext.
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ExceptionBreakpointsArguments))]
[JsonSerializable(typeof(ExceptionBreakpointsResponseBody))]
[JsonSerializable(typeof(Breakpoint))]
internal sealed partial class BreakpointJsonContext : JsonSerializerContext;
