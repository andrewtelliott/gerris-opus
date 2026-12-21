using System.Globalization;
using Gerris.Core.Results;

namespace Gerris.Debugging;

/// <summary>
/// A watch expression and what is known about its value. <see cref="Id"/> identifies the watch for as long as
/// the list exists and is never reused.
/// </summary>
public sealed record Watch(int Id, string Expression)
{
    /// <summary>
    /// The last successful result; kept when a later evaluation fails, so <see cref="EvaluationResult.Generation"/>
    /// tells which stop it is from. Null until an evaluation succeeds.
    /// </summary>
    public EvaluationResult? Value { get; init; }

    /// <summary>Why the latest evaluation failed; null when it succeeded or the watch was never evaluated.</summary>
    public OperationError? Error { get; init; }

    /// <summary>
    /// The <see cref="DebugSession.StopGeneration"/> of the latest evaluation; null until the watch was evaluated.
    /// The watch is up to date while this is the session's stop generation.
    /// </summary>
    public long? Generation { get; init; }
}

/// <summary>
/// The watch expressions of one debug session. Every time the session stops, all watches are evaluated (DAP
/// <c>evaluate</c>, context <c>watch</c>) in the frame the owner selects for that stop; each watch has its own
/// outcome, so one failing or hanging expression does not keep the others from updating. Leaving the stop cancels
/// evaluations still under way. Thread-safe.
/// <para>
/// Evaluating runs code in the debuggee, so each evaluation asks the permission callback first; without
/// <see cref="EvaluationPermission.Execute"/> nothing is sent and each watch reports the refusal.
/// </para>
/// </summary>
public sealed class WatchList : IDisposable
{
    /// <summary>Every stop costs one request per watch.</summary>
    public const int MaxWatches = 100;

    private readonly object _gate = new();
    private readonly DebugSession _session;
    private readonly Func<EvaluationPermission> _permission;
    private readonly Func<CancellationToken, Task<OperationResult<StackFrameHandle?>>>? _frameOnStop;
    private readonly TimeSpan? _evaluationTimeout;
    private Watch[] _watches = [];
    private CancellationTokenSource? _stopRefresh;
    private int _lastId;
    private StackFrameHandle? _frame;
    private bool _disposed;

    /// <param name="permission">Read before every evaluation round; without <see cref="EvaluationPermission.Execute"/> the round is refused and nothing is sent.</param>
    /// <param name="frameOnStop">
    /// Called once per stop that has watches to evaluate, off the session's event thread: the frame to evaluate
    /// them in (typically the top frame of the stopped thread), or null for the global scope. A failure becomes
    /// the error of every watch. Without it, watches are evaluated in the global scope.
    /// </param>
    /// <param name="evaluationTimeout">How long each watch may take; null uses <see cref="DebugSessionOptions.RequestTimeout"/>.</param>
    public WatchList(
        DebugSession session,
        Func<EvaluationPermission> permission,
        Func<CancellationToken, Task<OperationResult<StackFrameHandle?>>>? frameOnStop = null,
        TimeSpan? evaluationTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(permission);
        _session = session;
        _permission = permission;
        _frameOnStop = frameOnStop;
        _evaluationTimeout = evaluationTimeout;
        session.StateChanged += OnStateChanged;
    }

    /// <summary>The watches in the order they were added. A snapshot: later changes produce a new list.</summary>
    public IReadOnlyList<Watch> Watches
    {
        get
        {
            lock (_gate)
            {
                return _watches;
            }
        }
    }

    /// <summary>
    /// Raised after a watch was added or removed and after each evaluation outcome was recorded; read
    /// <see cref="Watches"/> for the new state. Handlers must not block.
    /// </summary>
    public event Action? Changed;

    /// <summary>The frame the watches are evaluated in now (set by <see cref="SetFrame"/>, a refresh or the stop); null for the global scope.</summary>
    public StackFrameHandle? Frame
    {
        get
        {
            lock (_gate)
            {
                return _frame;
            }
        }
    }

    /// <summary>
    /// Adds a watch; it is evaluated from the next stop on, or by <see cref="RefreshAsync"/>. Fails with
    /// <c>permission_denied</c> without execution permission, <c>invalid_argument</c>
    /// (<c>reason=empty_expression</c>) and <c>limit_exceeded</c> beyond <see cref="MaxWatches"/>.
    /// </summary>
    public OperationResult<Watch> Add(string expression)
    {
        if (DebugSession.RejectEvaluation(expression, _permission()) is { } rejection)
        {
            return rejection;
        }

        Watch watch;
        lock (_gate)
        {
            if (_watches.Length >= MaxWatches)
            {
                return new OperationError(ErrorCodes.LimitExceeded, $"A debug session has at most {MaxWatches} watch expressions.", new Dictionary<string, string>
                {
                    ["reason"] = "too_many_watches",
                    ["limit"] = MaxWatches.ToString(CultureInfo.InvariantCulture),
                });
            }

            watch = new Watch(++_lastId, expression);
            _watches = [.. _watches, watch];
        }

        Changed?.Invoke();
        return OperationResult.Success(watch);
    }

    /// <summary>
    /// Removes a watch and returns it as it was; <c>not_found</c> for an unknown or already removed id. An
    /// evaluation of it that is still under way is discarded.
    /// </summary>
    public OperationResult<Watch> Remove(int id)
    {
        Watch removed;
        lock (_gate)
        {
            var index = IndexOf(id);
            if (index < 0)
            {
                return new OperationError(ErrorCodes.NotFound, $"There is no watch {id}.", new Dictionary<string, string>
                {
                    ["reason"] = "unknown_watch",
                    ["watchId"] = id.ToString(CultureInfo.InvariantCulture),
                });
            }

            removed = _watches[index];
            _watches = [.. _watches.AsSpan(0, index), .. _watches.AsSpan(index + 1)];
        }

        Changed?.Invoke();
        return OperationResult.Success(removed);
    }

    /// <summary>
    /// Evaluates every watch now, in <paramref name="frame"/> or the global scope, and returns the watches
    /// afterwards. Per-watch failures are recorded in the watches, not returned; the only failure is
    /// <c>permission_denied</c>, in which case nothing is evaluated.
    /// </summary>
    public async Task<OperationResult<IReadOnlyList<Watch>>> RefreshAsync(
        StackFrameHandle? frame,
        CancellationToken cancellationToken = default)
    {
        if (DebugSession.DenyExecution(_permission()) is { } denied)
        {
            return denied;
        }

        lock (_gate)
        {
            _frame = frame;
        }

        await EvaluateAllAsync(frame, cancellationToken).ConfigureAwait(false);
        return OperationResult.Success(Watches);
    }

    /// <summary>
    /// Moves the evaluations to another frame of the current stop: every watch is evaluated there once, and results
    /// still under way for the previous frame are dropped. Setting the frame it already has does nothing.
    /// </summary>
    public void SetFrame(StackFrameHandle? frame)
    {
        // Read before taking the gate: the session's event thread takes the gate while holding its own lock.
        var stopped = _session.State == DebugSessionState.Stopped;
        CancellationTokenSource? obsolete;
        CancellationTokenSource? started = null;
        lock (_gate)
        {
            if (_disposed || Equals(frame, _frame))
            {
                return;
            }

            _frame = frame;
            obsolete = _stopRefresh;
            if (stopped && _watches.Length > 0)
            {
                started = new CancellationTokenSource();
            }

            _stopRefresh = started;
        }

        if (obsolete is not null)
        {
            _ = CancelAsync(obsolete);
        }

        if (started is { } refresh)
        {
            _ = Task.Run(() => EvaluateFrameAsync(refresh, frame));
        }
    }

    /// <summary>Stops following the session and cancels the evaluations of the current stop. The watches stay readable.</summary>
    public void Dispose()
    {
        CancellationTokenSource? obsolete;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            obsolete = _stopRefresh;
            _stopRefresh = null;
        }

        _session.StateChanged -= OnStateChanged;
        if (obsolete is not null)
        {
            _ = CancelAsync(obsolete);
        }
    }

    /// <summary>
    /// Runs under the session's lock on its event thread, so nothing here waits: the evaluations of the stop that
    /// ended are cancelled and those of a new stop started on the thread pool.
    /// </summary>
    private void OnStateChanged(DebugSessionStateChange change)
    {
        CancellationTokenSource? obsolete;
        CancellationTokenSource? started = null;
        CancellationToken stopEnded = default;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            obsolete = _stopRefresh;
            if (change.Current == DebugSessionState.Stopped && _watches.Length > 0)
            {
                started = new CancellationTokenSource();
                stopEnded = started.Token;
            }

            _stopRefresh = started;
        }

        if (obsolete is not null)
        {
            _ = CancelAsync(obsolete);
        }

        if (started is { } refresh)
        {
            _ = Task.Run(() => RefreshOnStopAsync(refresh, stopEnded));
        }
    }

    /// <summary>
    /// Whoever takes a refresh's cancellation source out of <see cref="_stopRefresh"/> ends it; the token was
    /// taken when the source was created, so it stays usable afterwards.
    /// </summary>
    private static async Task CancelAsync(CancellationTokenSource obsolete)
    {
        await obsolete.CancelAsync().ConfigureAwait(false);
        obsolete.Dispose();
    }

    private async Task RefreshOnStopAsync(CancellationTokenSource stop, CancellationToken stopEnded)
    {
        try
        {
            StackFrameHandle? frame = null;
            if (_frameOnStop is not null)
            {
                var generation = _session.StopGeneration;
                var selected = await _frameOnStop(stopEnded).ConfigureAwait(false);
                if (!selected.IsSuccess)
                {
                    lock (_gate)
                    {
                        _frame = null;
                    }

                    foreach (var watch in Watches)
                    {
                        Record(watch.Id, selected.Error, generation, null, stopEnded);
                    }

                    return;
                }

                frame = selected.Value;
            }

            lock (_gate)
            {
                _frame = frame;
            }

            await EvaluateAllAsync(frame, stopEnded).ConfigureAwait(false);
        }
        finally
        {
            Release(stop);
        }
    }

    private async Task EvaluateFrameAsync(CancellationTokenSource stop, StackFrameHandle? frame)
    {
        try
        {
            await EvaluateAllAsync(frame, stop.Token).ConfigureAwait(false);
        }
        finally
        {
            Release(stop);
        }
    }

    /// <summary>Ends a refresh's cancellation source unless a newer refresh has already replaced it.</summary>
    private void Release(CancellationTokenSource stop)
    {
        bool owned;
        lock (_gate)
        {
            owned = _stopRefresh == stop;
            if (owned)
            {
                _stopRefresh = null;
            }
        }

        if (owned)
        {
            stop.Dispose();
        }
    }

    /// <summary>
    /// Sends all evaluations at once, so the time one expression takes (up to its timeout) is not added to the
    /// others'.
    /// </summary>
    private Task EvaluateAllAsync(StackFrameHandle? frame, CancellationToken cancellationToken)
    {
        var watches = Watches;
        if (watches.Count == 0)
        {
            return Task.CompletedTask;
        }

        var generation = _session.StopGeneration;
        var permission = _permission();
        if (DebugSession.DenyExecution(permission) is { } denied)
        {
            foreach (var watch in watches)
            {
                Record(watch.Id, denied, generation, frame, cancellationToken);
            }

            return Task.CompletedTask;
        }

        var evaluations = new Task[watches.Count];
        for (var i = 0; i < evaluations.Length; i++)
        {
            evaluations[i] = EvaluateAsync(watches[i], frame, permission, generation, cancellationToken);
        }

        return Task.WhenAll(evaluations);
    }

    private async Task EvaluateAsync(Watch watch, StackFrameHandle? frame, EvaluationPermission permission, long generation, CancellationToken cancellationToken)
    {
        var result = await _session.EvaluateAsync(
            watch.Expression, EvaluateContext.Watch, permission, frame, _evaluationTimeout, cancellationToken).ConfigureAwait(false);
        Record(watch.Id, result, generation, frame, cancellationToken);
    }

    /// <summary>
    /// Stores one watch's outcome: a result replaces the value and clears the error; a failure sets the error and
    /// keeps the last value. Not an outcome, so nothing changes: the evaluation was abandoned
    /// (<paramref name="cancellationToken"/>), its frame was no longer current (<c>stale_version</c>), the watch
    /// was removed meanwhile, or an evaluation at a later stop has already been recorded.
    /// </summary>
    private void Record(int id, OperationResult<EvaluationResult> result, long generation, StackFrameHandle? frame, CancellationToken cancellationToken)
    {
        if (generation != _session.StopGeneration)
        {
            return;
        }

        if (!result.IsSuccess
            && (result.Error.Code == ErrorCodes.StaleVersion || (result.Error.Code == ErrorCodes.Cancelled && cancellationToken.IsCancellationRequested)))
        {
            return;
        }

        lock (_gate)
        {
            var index = IndexOf(id);
            if (index < 0)
            {
                return;
            }

            if (!Equals(frame, _frame))
            {
                return;
            }

            var watch = _watches[index];
            var evaluatedIn = result.IsSuccess ? result.Value.Generation : generation;
            if (watch.Generation > evaluatedIn)
            {
                return;
            }

            var watches = (Watch[])_watches.Clone();
            watches[index] = result.IsSuccess
                ? watch with { Value = result.Value, Error = null, Generation = evaluatedIn }
                : watch with { Error = result.Error, Generation = evaluatedIn };
            _watches = watches;
        }

        Changed?.Invoke();
    }

    /// <summary>Call under <see cref="_gate"/>.</summary>
    private int IndexOf(int id)
    {
        for (var i = 0; i < _watches.Length; i++)
        {
            if (_watches[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }
}
