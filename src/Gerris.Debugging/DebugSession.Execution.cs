using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>
/// A thread of the debuggee. <see cref="Id"/> is the adapter's thread id, unique within its debug session only.
/// <see cref="Name"/> is null for a thread known from events that the adapter has not listed yet.
/// <see cref="IsStopped"/>: the adapter reported the thread as suspended and nothing has resumed it since.
/// </summary>
public sealed record DebugThread(int Id, string? Name, bool IsStopped);

/// <summary>DAP <c>SteppingGranularity</c>: how far one step runs.</summary>
public enum SteppingGranularity
{
    /// <summary>Until the current statement has finished; what adapters assume when none is given.</summary>
    Statement,

    /// <summary>Until the current source line has executed.</summary>
    Line,

    /// <summary>One machine instruction.</summary>
    Instruction,
}

/// <summary>
/// One DAP <c>stopped</c> event. <see cref="Sequence"/> numbers the session's stops 1, 2, 3… in arrival order.
/// <see cref="StopGeneration"/> is the session's <see cref="DebugSession.StopGeneration"/> when the stop arrived:
/// while it still equals the session's value, nothing has resumed since.
/// <see cref="Reason"/> is the adapter's reason (<c>step</c>, <c>breakpoint</c>, <c>exception</c>, <c>pause</c>,
/// <c>entry</c>, … an open set; empty if the adapter gave none). <see cref="AllThreadsStopped"/> is true when the
/// adapter announced that all threads stopped, or named no thread (the stop then concerns the whole debuggee).
/// </summary>
public sealed record DebugStop(
    long Sequence,
    long StopGeneration,
    string Reason,
    string? Description,
    int? ThreadId,
    bool AllThreadsStopped,
    bool PreserveFocusHint,
    string? Text,
    IReadOnlyList<int> HitBreakpointIds);

/// <summary>
/// The adapter acknowledged <c>pause</c> for <see cref="ThreadId"/>; the thread stops later. Passing
/// <see cref="StopSequence"/> to <see cref="DebugSession.WaitForStopAsync"/> waits for that stop.
/// </summary>
public sealed record DebugPause(int ThreadId, long StopSequence);

/// <summary>
/// The adapter resumed execution for a <c>continue</c> or step request addressed to <see cref="ThreadId"/>.
/// <see cref="AllThreadsContinued"/> is false when only that thread was resumed and other suspended threads stay
/// suspended. <see cref="StopSequence"/> is the session's stop sequence when the adapter answered: passing it to
/// <see cref="DebugSession.WaitForStopAsync"/> yields the first stop after this resume, even one that has
/// already arrived.
/// </summary>
public sealed record DebugResume(int ThreadId, bool AllThreadsContinued, long StopSequence);

public sealed partial class DebugSession
{
    private const string ThreadsCommand = "threads";
    private const string PauseCommand = "pause";
    private const string ContinueCommand = "continue";

    /// <summary>How many of the latest stops <see cref="WaitForStopAsync"/> can still hand out.</summary>
    internal const int StopHistoryLimit = 64;

    /// <summary>The longest due time a timer accepts.</summary>
    private const double MaxTimerMilliseconds = uint.MaxValue - 1;

    private readonly List<DebugThread> _threads = [];
    private readonly List<DebugStop> _stops = [];
    private readonly List<TaskCompletionSource<OperationResult<DebugStop>>> _stopWaiters = [];

    /// <summary>
    /// The most recent stop recorded, or null before the first one. Its <see cref="DebugStop.ThreadId"/> names the
    /// thread the default watch frame is read from.
    /// </summary>
    public DebugStop? LastStop
    {
        get
        {
            lock (_gate)
            {
                return _stops.Count == 0 ? null : _stops[^1];
            }
        }
    }

    /// <summary>
    /// A stop concerned all threads and no request or event has resumed all of them since: every thread without a
    /// recorded resume of its own, listed or not, is suspended.
    /// </summary>
    private bool _unlistedStopped;
    private bool _threadsChanged;
    private int? _selectedThread;
    private long _stopSequence;

    /// <summary>
    /// The threads the session knows: those of the last <see cref="ListThreadsAsync"/> answer in the adapter's
    /// order, kept current by <c>thread</c> events (a started thread is appended, an exited one removed) and by
    /// <c>stopped</c>/<c>continued</c> events and resume responses (<see cref="DebugThread.IsStopped"/>). Thread
    /// ids are the adapter's own and are never renumbered. Empty once the session has terminated.
    /// </summary>
    public IReadOnlyList<DebugThread> Threads
    {
        get
        {
            lock (_gate)
            {
                return _threads.ToArray();
            }
        }
    }

    /// <summary>
    /// The thread that execution requests address when none is named: the thread of the latest <c>stopped</c>
    /// event (unless that event carried <c>preserveFocusHint</c> and a thread was already selected) or the one
    /// chosen with <see cref="SelectThread"/>. When that thread goes away, the first stopped thread, else the
    /// first known thread, takes its place. Null while no thread is known.
    /// </summary>
    public int? SelectedThreadId
    {
        get
        {
            lock (_gate)
            {
                return _selectedThread;
            }
        }
    }

    /// <summary>The <see cref="DebugStop.Sequence"/> of the latest stop; 0 before the first one.</summary>
    public long StopSequence
    {
        get
        {
            lock (_gate)
            {
                return _stopSequence;
            }
        }
    }

    /// <summary>
    /// Raised when <see cref="Threads"/> or <see cref="SelectedThreadId"/> changed, while the session's lock is
    /// held: handlers must return quickly and must not wait for the session.
    /// </summary>
    public event Action? ThreadsChanged;

    /// <summary>
    /// Sends <c>threads</c> and replaces <see cref="Threads"/> with the answer: threads the adapter no longer
    /// lists are removed, the others keep their id and stopped state, new ones are added. The answer is applied
    /// in arrival order with the adapter's events, also when the caller has stopped waiting. A response that does
    /// not list threads as the specification requires fails with <c>provider_failure</c>
    /// (<c>reason=malformed_response</c>) and changes nothing.
    /// </summary>
    public async Task<OperationResult<IReadOnlyList<DebugThread>>> ListThreadsAsync(CancellationToken cancellationToken = default)
    {
        if (Reject(ThreadsCommand) is { } rejection)
        {
            return rejection;
        }

        DebugThread[]? listed = null;
        var response = await _connection.RequestAsync(
            ThreadsCommand,
            default(JsonElement),
            _options.RequestTimeout,
            cancellationToken,
            answer =>
            {
                listed = OnThreadsResponse(answer);
            }).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        if (listed is null)
        {
            return new OperationError(ErrorCodes.ProviderFailure, "The debug adapter's threads response does not list threads with an id and a name.", new Dictionary<string, string>
            {
                ["reason"] = "malformed_response",
                ["command"] = ThreadsCommand,
            });
        }

        return OperationResult.Success<IReadOnlyList<DebugThread>>(listed);
    }

    /// <summary>Makes a known thread the <see cref="SelectedThreadId"/>; <c>not_found</c> for any other id.</summary>
    public OperationResult<Unit> SelectThread(int threadId)
    {
        lock (_gate)
        {
            if (IndexOfThread(threadId) < 0)
            {
                return new OperationError(ErrorCodes.NotFound, $"The debug session knows no thread {threadId}.", new Dictionary<string, string>
                {
                    ["reason"] = "unknown_thread",
                    ["threadId"] = threadId.ToString(CultureInfo.InvariantCulture),
                });
            }

            if (_selectedThread != threadId)
            {
                _selectedThread = threadId;
                _threadsChanged = true;
                RaiseThreadsChanged();
            }

            return OperationResult.Success();
        }
    }

    /// <summary>
    /// Sends <c>pause</c> for a running thread (<paramref name="threadId"/>, or the selected thread). The adapter
    /// only acknowledges; the stop is reported later by a <c>stopped</c> event (see
    /// <see cref="WaitForStopAsync"/>). Allowed while the session runs, and for a thread that runs while others
    /// are suspended. Rejected without contacting the adapter otherwise (<c>invalid_state</c>), or when no thread
    /// is named or selected (<c>invalid_argument</c>, <c>reason=no_thread</c>).
    /// </summary>
    public async Task<OperationResult<DebugPause>> PauseAsync(int? threadId = null, CancellationToken cancellationToken = default)
    {
        // With no thread given or selected, pause the first thread the adapter lists; the adapter may list none.
        if (threadId is null && SelectedThreadId is null)
        {
            var listed = await ListThreadsAsync(cancellationToken).ConfigureAwait(false);
            if (!listed.IsSuccess)
            {
                return listed.Error;
            }

            threadId = listed.Value.Count > 0 ? listed.Value[0].Id : null;
        }

        if (RejectExecution(PauseCommand, threadId, out var thread) is { } rejection)
        {
            return rejection;
        }

        var stopSequence = 0L;
        var response = await _connection.RequestAsync(
            PauseCommand,
            new PauseArguments { ThreadId = thread },
            DapExecutionJsonContext.Default.PauseArguments,
            _options.RequestTimeout,
            cancellationToken,
            answer =>
            {
                if (answer.IsSuccess)
                {
                    stopSequence = StopSequence;
                }
            }).ConfigureAwait(false);
        return response.IsSuccess ? OperationResult.Success(new DebugPause(thread, stopSequence)) : response.Error;
    }

    /// <summary>
    /// Sends <c>continue</c> for a stopped thread (<paramref name="threadId"/>, or the selected thread).
    /// <paramref name="singleThread"/> asks the adapter to resume only that thread and needs
    /// <c>supportsSingleThreadExecutionRequests</c> (<c>unsupported</c> otherwise). The response decides what
    /// resumed: unless it says <c>allThreadsContinued: false</c>, every thread runs again.
    /// Rejected without contacting the adapter (<c>invalid_state</c>) while the session is not stopped or the
    /// thread is running (<c>reason=thread_running</c>).
    /// </summary>
    public Task<OperationResult<DebugResume>> ContinueAsync(int? threadId = null, bool singleThread = false, CancellationToken cancellationToken = default) =>
        ResumeAsync(ContinueCommand, threadId, singleThread, null, cancellationToken);

    /// <summary>
    /// Sends <c>stepIn</c>: the thread steps into a call, or like <see cref="StepOverAsync"/> when there is
    /// nothing to step into. Threads, capabilities and rejections as for <see cref="StepOverAsync"/>.
    /// </summary>
    public Task<OperationResult<DebugResume>> StepInAsync(
        int? threadId = null,
        bool singleThread = false,
        SteppingGranularity? granularity = null,
        CancellationToken cancellationToken = default) =>
        ResumeAsync("stepIn", threadId, singleThread, granularity, cancellationToken);

    /// <summary>
    /// Sends <c>next</c>: a stopped thread (<paramref name="threadId"/>, or the selected thread) executes one
    /// step while all other threads run freely; with <paramref name="singleThread"/>
    /// (<c>supportsSingleThreadExecutionRequests</c>) the other suspended threads stay suspended. A
    /// <paramref name="granularity"/> needs <c>supportsSteppingGranularity</c>; without one the adapter steps by
    /// statement. An option the adapter does not support is rejected (<c>unsupported</c>,
    /// <c>reason=capability_missing</c>) rather than dropped. The adapter answers first and reports the end of the
    /// step with a <c>stopped</c> event (see <see cref="WaitForStopAsync"/>). Rejected without contacting the
    /// adapter (<c>invalid_state</c>) while the session is not stopped or the thread is running.
    /// </summary>
    public Task<OperationResult<DebugResume>> StepOverAsync(
        int? threadId = null,
        bool singleThread = false,
        SteppingGranularity? granularity = null,
        CancellationToken cancellationToken = default) =>
        ResumeAsync("next", threadId, singleThread, granularity, cancellationToken);

    /// <summary>
    /// Sends <c>stepOut</c>: the thread runs until it returns from the current function. Threads, capabilities
    /// and rejections as for <see cref="StepOverAsync"/>.
    /// </summary>
    public Task<OperationResult<DebugResume>> StepOutAsync(
        int? threadId = null,
        bool singleThread = false,
        SteppingGranularity? granularity = null,
        CancellationToken cancellationToken = default) =>
        ResumeAsync("stepOut", threadId, singleThread, granularity, cancellationToken);

    /// <summary>
    /// Returns the first stop whose <see cref="DebugStop.Sequence"/> is greater than
    /// <paramref name="afterSequence"/>: at once if it has already arrived, so a stop between two calls is never
    /// missed; otherwise when it arrives. Pass the sequence of the last stop handled, the
    /// <c>StopSequence</c> a resume or pause returned, or 0 for the earliest stop. The latest
    /// <see cref="StopHistoryLimit"/> stops are retained; an older cursor yields the oldest retained stop.
    /// <para>
    /// Fails with <c>timeout</c> (<c>reason=stop_timeout</c>) when no stop arrives within
    /// <paramref name="timeout"/> (<see cref="Timeout.InfiniteTimeSpan"/> waits without limit, zero only looks),
    /// <c>cancelled</c> when <paramref name="cancellationToken"/> is cancelled, and <c>invalid_state</c>
    /// (<c>reason=session_terminated</c>) as soon as the session terminates or its connection ends, also when it
    /// already has. A negative sequence, one the session has not reached, or an unusable timeout is
    /// <c>invalid_argument</c>.
    /// </para>
    /// </summary>
    public async Task<OperationResult<DebugStop>> WaitForStopAsync(long afterSequence, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout != Timeout.InfiniteTimeSpan && (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > MaxTimerMilliseconds))
        {
            return new OperationError(ErrorCodes.InvalidArgument, "The timeout must be zero, positive (at most 49 days) or infinite.", new Dictionary<string, string>
            {
                ["reason"] = "invalid_timeout",
            });
        }

        TaskCompletionSource<OperationResult<DebugStop>> waiter;
        lock (_gate)
        {
            if (afterSequence < 0 || afterSequence > _stopSequence)
            {
                return new OperationError(ErrorCodes.InvalidArgument, $"Stop sequence {afterSequence} is not one this debug session has reached (latest: {_stopSequence}).", new Dictionary<string, string>
                {
                    ["reason"] = "unknown_sequence",
                    ["afterSequence"] = afterSequence.ToString(CultureInfo.InvariantCulture),
                    ["stopSequence"] = _stopSequence.ToString(CultureInfo.InvariantCulture),
                });
            }

            if (_state == DebugSessionState.Terminated)
            {
                return SessionTerminated();
            }

            if (afterSequence < _stopSequence)
            {
                // The retained stops are numbered consecutively up to _stopSequence.
                var oldest = _stopSequence - _stops.Count + 1;
                return OperationResult.Success(_stops[(int)Math.Max(0, afterSequence + 1 - oldest)]);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return StopWaitCancelled();
            }

            if (timeout == TimeSpan.Zero)
            {
                return StopWaitTimedOut(timeout);
            }

            waiter = new TaskCompletionSource<OperationResult<DebugStop>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopWaiters.Add(waiter);
        }

        OperationResult<DebugStop> result;
        using (cancellationToken.UnsafeRegister(_ => waiter.TrySetResult(StopWaitCancelled()), null))
        using (timeout == Timeout.InfiniteTimeSpan
            ? null
            : _options.Time.CreateTimer(_ => waiter.TrySetResult(StopWaitTimedOut(timeout)), null, timeout, Timeout.InfiniteTimeSpan))
        {
            result = await waiter.Task.ConfigureAwait(false);
        }

        lock (_gate)
        {
            // Still listed after a timeout or cancellation; a stop or the end of the session has cleared the list.
            _stopWaiters.Remove(waiter);
        }

        return result;
    }

    private async Task<OperationResult<DebugResume>> ResumeAsync(
        string command,
        int? threadId,
        bool singleThread,
        SteppingGranularity? granularity,
        CancellationToken cancellationToken)
    {
        var granularityName = granularity switch
        {
            null => null,
            SteppingGranularity.Statement => "statement",
            SteppingGranularity.Line => "line",
            SteppingGranularity.Instruction => "instruction",
            _ => throw new ArgumentOutOfRangeException(nameof(granularity)),
        };
        if (RejectExecution(command, threadId, out var thread) is { } rejection)
        {
            return rejection;
        }

        var capabilities = Capabilities;
        if (singleThread && !capabilities.Supports(DapCapability.SupportsSingleThreadExecutionRequests))
        {
            return OptionUnsupported(command, "singleThread", DapCapability.SupportsSingleThreadExecutionRequests);
        }

        if (granularityName is not null && !capabilities.Supports(DapCapability.SupportsSteppingGranularity))
        {
            return OptionUnsupported(command, "granularity", DapCapability.SupportsSteppingGranularity);
        }

        DebugResume? resumed = null;
        void OnResponse(OperationResult<JsonElement> answer)
        {
            if (answer.IsSuccess)
            {
                var onlyThread = ResumesOnlyThread(command, singleThread, answer.Value);
                resumed = new DebugResume(thread, !onlyThread, OnResumed(thread, onlyThread));
            }
        }

        bool? single = singleThread ? true : null;
        var response = command == ContinueCommand
            ? await _connection.RequestAsync(
                command,
                new ContinueArguments { ThreadId = thread, SingleThread = single },
                DapExecutionJsonContext.Default.ContinueArguments,
                _options.RequestTimeout,
                cancellationToken,
                OnResponse).ConfigureAwait(false)
            : await _connection.RequestAsync(
                command,
                new StepArguments { ThreadId = thread, SingleThread = single, Granularity = granularityName },
                DapExecutionJsonContext.Default.StepArguments,
                _options.RequestTimeout,
                cancellationToken,
                OnResponse).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        return OperationResult.Success(resumed!);
    }

    /// <summary>
    /// Why an execution request cannot be sent now, or null with the thread it addresses. On top of the session
    /// rules of <see cref="Reject"/>: <c>pause</c> may also target a thread that still runs while the session as a
    /// whole is stopped, and the resume requests need their own thread to be stopped.
    /// </summary>
    private OperationError? RejectExecution(string command, int? requested, out int threadId)
    {
        lock (_gate)
        {
            var resolved = requested ?? _selectedThread;
            threadId = resolved ?? 0;
            var stopped = resolved is { } id && IsThreadStopped(id);
            var pausesRunningThread = command == PauseCommand && resolved is not null && !stopped
                && _initialized && _state == DebugSessionState.Stopped;
            if (!pausesRunningThread && Reject(command) is { } rejection)
            {
                return rejection;
            }

            if (resolved is null)
            {
                return new OperationError(ErrorCodes.InvalidArgument, $"'{command}' needs a thread: none was given and the debug session has no selected thread.", new Dictionary<string, string>
                {
                    ["reason"] = "no_thread",
                    ["command"] = command,
                });
            }

            if (command != PauseCommand && !stopped)
            {
                return new OperationError(ErrorCodes.InvalidState, $"'{command}' is not allowed while thread {threadId} is running.", new Dictionary<string, string>
                {
                    ["reason"] = "thread_running",
                    ["command"] = command,
                    ["threadId"] = threadId.ToString(CultureInfo.InvariantCulture),
                });
            }

            return null;
        }
    }

    private OperationError OptionUnsupported(string command, string option, string capability) =>
        new(ErrorCodes.Unsupported, $"The '{Configuration.Type}' debug adapter does not support '{option}' for '{command}' (capability {capability}).", new Dictionary<string, string>
        {
            ["reason"] = "capability_missing",
            ["command"] = command,
            ["option"] = option,
            ["capability"] = capability,
        });

    /// <summary>
    /// The state effect of a resume request sent through <see cref="RequestAsync"/>: the same bookkeeping as the
    /// typed requests, from the request's own <c>threadId</c> and <c>singleThread</c> arguments.
    /// </summary>
    private Action<OperationResult<JsonElement>> ResumeEffect(string command, JsonElement arguments)
    {
        var threadId = Int32Property(arguments, "threadId");
        var singleThread = IsTrue(arguments, "singleThread") && Capabilities.Supports(DapCapability.SupportsSingleThreadExecutionRequests);
        return response =>
        {
            if (response.IsSuccess)
            {
                OnResumed(threadId, ResumesOnlyThread(command, singleThread, response.Value));
            }
        };
    }

    /// <summary>
    /// Whether a successful resume left other suspended threads suspended. <c>continue</c>: "If not all threads
    /// were resumed, the `allThreadsContinued` attribute of the response should be set to false". The step
    /// requests have no response body: they "allow all other threads to run freely by resuming them" unless
    /// <c>singleThread</c> "prevents other suspended threads from resuming".
    /// </summary>
    private static bool ResumesOnlyThread(string command, bool singleThread, JsonElement responseBody) =>
        command == ContinueCommand ? LeavesThreadsStopped(responseBody) : singleThread;

    /// <summary>
    /// Execution continued: for every thread, or only for <paramref name="threadId"/>. Runs on the read loop
    /// (resume responses and <c>continued</c> events), so it is ordered with the stops around it. Returns the stop
    /// sequence at that moment.
    /// </summary>
    private long OnResumed(int? threadId, bool onlyThread)
    {
        lock (_gate)
        {
            if (!onlyThread)
            {
                Apply(DebugSessionTrigger.Resumed);
            }
            else if (threadId is { } id && _state != DebugSessionState.Terminated)
            {
                var wasStopped = IsThreadStopped(id);
                SetThreadStopped(id, false);
                if (!AnyThreadStopped())
                {
                    // The last suspended thread runs again, so the debuggee as a whole does.
                    Apply(DebugSessionTrigger.Resumed);
                }
                else if (wasStopped && _state == DebugSessionState.Stopped)
                {
                    // "Once execution resumes, object references become invalid and DAP clients must not use
                    // them": the session stays stopped for its other threads, but what was read before is stale.
                    _stopGeneration++;
                }

                RaiseThreadsChanged();
            }

            return _stopSequence;
        }
    }

    /// <summary>
    /// A <c>stopped</c> event. Read leniently, because whatever the body looks like the debuggee has stopped.
    /// With <c>allThreadsStopped</c>, or without a <c>threadId</c>, the stop concerns every thread; otherwise
    /// "only the thread with the given `threadId` can be expanded".
    /// </summary>
    private void OnStopped(JsonElement body)
    {
        var threadId = Int32Property(body, "threadId");
        var allThreads = threadId is null || IsTrue(body, "allThreadsStopped");
        var preserveFocus = IsTrue(body, "preserveFocusHint");
        IReadOnlyList<int> hitBreakpointIds = [];
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("hitBreakpointIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
        {
            var hit = new List<int>(ids.GetArrayLength());
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var breakpointId))
                {
                    hit.Add(breakpointId);
                }
            }

            hitBreakpointIds = hit;
        }

        lock (_gate)
        {
            if (_state == DebugSessionState.Terminated)
            {
                return;
            }

            if (allThreads)
            {
                _unlistedStopped = true;
                for (var index = 0; index < _threads.Count; index++)
                {
                    if (!_threads[index].IsStopped)
                    {
                        _threads[index] = _threads[index] with { IsStopped = true };
                        _threadsChanged = true;
                    }
                }
            }

            if (threadId is { } stoppedThread)
            {
                SetThreadStopped(stoppedThread, true);

                // "A value of true hints to the client that this event should not change the focus."
                if (_selectedThread != stoppedThread && (!preserveFocus || _selectedThread is null))
                {
                    _selectedThread = stoppedThread;
                    _threadsChanged = true;
                }
            }

            EnsureSelectedThread();
            Apply(DebugSessionTrigger.Stopped);
            var stop = new DebugStop(
                ++_stopSequence,
                _stopGeneration,
                StringProperty(body, "reason") ?? string.Empty,
                StringProperty(body, "description"),
                threadId,
                allThreads,
                preserveFocus,
                StringProperty(body, "text"),
                hitBreakpointIds);
            if (_stops.Count == StopHistoryLimit)
            {
                _stops.RemoveAt(0);
            }

            _stops.Add(stop);

            // Every waiter's cursor is at most the previous sequence, so this stop is the one each waits for.
            foreach (var waiter in _stopWaiters)
            {
                waiter.TrySetResult(OperationResult.Success(stop));
            }

            _stopWaiters.Clear();
            RaiseThreadsChanged();
        }
    }

    /// <summary>A <c>thread</c> event: "a thread has started or exited". Other reasons are ignored.</summary>
    private void OnThreadEvent(JsonElement body)
    {
        if (Int32Property(body, "threadId") is not { } threadId)
        {
            return;
        }

        var reason = StringProperty(body, "reason");
        lock (_gate)
        {
            if (_state == DebugSessionState.Terminated)
            {
                return;
            }

            var index = IndexOfThread(threadId);
            if (reason == "started" && index < 0)
            {
                _threads.Add(new DebugThread(threadId, null, _unlistedStopped));
                _threadsChanged = true;
            }
            else if (reason == "exited" && index >= 0)
            {
                _threads.RemoveAt(index);
                _threadsChanged = true;
                if (_state == DebugSessionState.Stopped && !AnyThreadStopped())
                {
                    // The only suspended thread is gone: nothing of the debuggee is stopped any more.
                    Apply(DebugSessionTrigger.Resumed);
                }
            }

            EnsureSelectedThread();
            RaiseThreadsChanged();
        }
    }

    /// <summary>
    /// Applies a <c>threads</c> response on the read loop; returns the resulting list, or null when the request
    /// failed or the body is not a <c>ThreadsResponse</c> body.
    /// </summary>
    private DebugThread[]? OnThreadsResponse(OperationResult<JsonElement> response)
    {
        if (!response.IsSuccess)
        {
            return null;
        }

        ThreadsResponseBody? body = null;
        try
        {
            if (response.Value.ValueKind == JsonValueKind.Object)
            {
                body = response.Value.Deserialize(DapExecutionJsonContext.Default.ThreadsResponseBody);
            }
        }
        catch (JsonException)
        {
            body = null;
        }

        if (body is null)
        {
            return null;
        }

        lock (_gate)
        {
            if (_state == DebugSessionState.Terminated)
            {
                return [];
            }

            var stopped = new Dictionary<int, bool>(_threads.Count);
            foreach (var thread in _threads)
            {
                stopped[thread.Id] = thread.IsStopped;
            }

            // "Unique identifier for the thread": a repeated id is listed once.
            var listed = new List<DebugThread>(body.Threads.Length);
            var seen = new HashSet<int>();
            foreach (var thread in body.Threads)
            {
                if (thread is null)
                {
                    return null;
                }

                if (seen.Add(thread.Id))
                {
                    listed.Add(new DebugThread(thread.Id, thread.Name, stopped.TryGetValue(thread.Id, out var isStopped) ? isStopped : _unlistedStopped));
                }
            }

            if (!listed.SequenceEqual(_threads))
            {
                _threads.Clear();
                _threads.AddRange(listed);
                _threadsChanged = true;
            }

            EnsureSelectedThread();
            if (_state == DebugSessionState.Stopped && !AnyThreadStopped())
            {
                Apply(DebugSessionTrigger.Resumed);
            }

            RaiseThreadsChanged();
            return _threads.ToArray();
        }
    }

    /// <summary>
    /// Runs under the lock for every state transition, before <see cref="StateChanged"/> is raised: the stop
    /// generation, the threads and the stop waiters change together with the state.
    /// </summary>
    private void OnTransition(DebugSessionStateChange change)
    {
        if (change.Previous == DebugSessionState.Stopped || change.Current == DebugSessionState.Stopped)
        {
            _stopGeneration++;
        }

        if (change.Previous == DebugSessionState.Stopped)
        {
            // Leaving the stopped state means every thread runs again (or the session is over).
            _unlistedStopped = false;
            for (var index = 0; index < _threads.Count; index++)
            {
                if (_threads[index].IsStopped)
                {
                    _threads[index] = _threads[index] with { IsStopped = false };
                    _threadsChanged = true;
                }
            }
        }

        if (change.Current == DebugSessionState.Terminated)
        {
            _threadsChanged |= _threads.Count > 0 || _selectedThread is not null;
            _threads.Clear();
            _selectedThread = null;
            var terminated = SessionTerminated();
            foreach (var waiter in _stopWaiters)
            {
                waiter.TrySetResult(terminated);
            }

            _stopWaiters.Clear();
        }

        RaiseThreadsChanged();
    }

    private int IndexOfThread(int threadId)
    {
        for (var index = 0; index < _threads.Count; index++)
        {
            if (_threads[index].Id == threadId)
            {
                return index;
            }
        }

        return -1;
    }

    private bool IsThreadStopped(int threadId)
    {
        var index = IndexOfThread(threadId);
        return index < 0 ? _unlistedStopped : _threads[index].IsStopped;
    }

    private bool AnyThreadStopped() => _unlistedStopped || _threads.Exists(static thread => thread.IsStopped);

    /// <summary>Records the state of one thread, adding a thread the session did not know.</summary>
    private void SetThreadStopped(int threadId, bool stopped)
    {
        var index = IndexOfThread(threadId);
        if (index < 0)
        {
            _threads.Add(new DebugThread(threadId, null, stopped));
            _threadsChanged = true;
        }
        else if (_threads[index].IsStopped != stopped)
        {
            _threads[index] = _threads[index] with { IsStopped = stopped };
            _threadsChanged = true;
        }
    }

    /// <summary>Keeps the selection on a known thread: the first stopped one, else the first, when it is lost.</summary>
    private void EnsureSelectedThread()
    {
        if (_selectedThread is { } selected && IndexOfThread(selected) >= 0)
        {
            return;
        }

        var fallback = _threads.Find(static thread => thread.IsStopped) ?? (_threads.Count > 0 ? _threads[0] : null);
        if (_selectedThread != fallback?.Id)
        {
            _selectedThread = fallback?.Id;
            _threadsChanged = true;
        }
    }

    private void RaiseThreadsChanged()
    {
        if (_threadsChanged)
        {
            _threadsChanged = false;
            ThreadsChanged?.Invoke();
        }
    }

    private static OperationError SessionTerminated() =>
        InvalidState("session_terminated", "The debug session has terminated, so the debuggee will not stop again.");

    private static OperationError StopWaitCancelled() =>
        new(ErrorCodes.Cancelled, "Waiting for the debuggee to stop was cancelled.");

    private static OperationError StopWaitTimedOut(TimeSpan timeout) =>
        new(ErrorCodes.Timeout, $"The debuggee did not stop within {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s.", new Dictionary<string, string>
        {
            ["reason"] = "stop_timeout",
        });

    private static int? Int32Property(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static string? StringProperty(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool IsTrue(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}

// Mirrors of Debug Adapter Protocol 1.71 types (https://microsoft.github.io/debug-adapter-protocol/specification,
// captured 2026-12-14; the vendored schema is tests/Gerris.Debugging.Tests/Spec/debugAdapterProtocol.json).

/// <summary>DAP <c>PauseArguments</c>.</summary>
internal sealed record PauseArguments
{
    public required int ThreadId { get; init; }
}

/// <summary>DAP <c>ContinueArguments</c>.</summary>
internal sealed record ContinueArguments
{
    public required int ThreadId { get; init; }

    public bool? SingleThread { get; init; }
}

/// <summary>
/// DAP <c>NextArguments</c> and <c>StepOutArguments</c> (identical), and <c>StepInArguments</c> without the
/// optional <c>targetId</c>. <see cref="Granularity"/> is a <c>SteppingGranularity</c> value.
/// </summary>
internal sealed record StepArguments
{
    public required int ThreadId { get; init; }

    public bool? SingleThread { get; init; }

    public string? Granularity { get; init; }
}

/// <summary>DAP <c>Thread</c>.</summary>
internal sealed record DapThread
{
    public required int Id { get; init; }

    public required string Name { get; init; }
}

/// <summary>Body of the <c>threads</c> response.</summary>
internal sealed record ThreadsResponseBody
{
    public required DapThread[] Threads { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(PauseArguments))]
[JsonSerializable(typeof(ContinueArguments))]
[JsonSerializable(typeof(StepArguments))]
[JsonSerializable(typeof(ThreadsResponseBody))]
internal sealed partial class DapExecutionJsonContext : JsonSerializerContext;
