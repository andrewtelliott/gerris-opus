using System.Globalization;
using Gerris.Core.Events;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;
using Gerris.Debugging.Protocol;
using Gerris.Platform.Processes;

namespace Gerris.Debugging;

/// <summary>
/// Starts the debug adapter for a configuration: the process boundary of <see cref="DebugSessionManager"/>.
/// It must give up when <paramref name="cancellationToken"/> is cancelled; an adapter that cannot be started is a
/// failed result. The manager owns every connection that is returned and disposes it exactly once.
/// </summary>
public delegate ValueTask<OperationResult<DebugAdapterConnection>> DebugAdapterStarter(DebugConfiguration configuration, CancellationToken cancellationToken);

/// <summary>
/// A started debug adapter: the two streams of its DAP connection and how to end it. Disposing ends the adapter
/// (for a process: its whole process tree); the streams are unusable afterwards.
/// </summary>
public sealed class DebugAdapterConnection : IAsyncDisposable
{
    private Func<ValueTask>? _release;

    /// <param name="fromAdapter">The adapter's output (its stdout in single-session mode).</param>
    /// <param name="toAdapter">The adapter's input (its stdin in single-session mode).</param>
    /// <param name="release">Ends the adapter and frees what the connection holds; runs once, on dispose.</param>
    /// <param name="runInTerminal">
    /// Answers the adapter's <c>runInTerminal</c> requests for this session, in place of
    /// <see cref="DebugSessionOptions.RunInTerminal"/>; null keeps the manager's options.
    /// </param>
    public DebugAdapterConnection(Stream fromAdapter, Stream toAdapter, Func<ValueTask>? release = null, Func<RunInTerminalRequest, OperationResult<int>>? runInTerminal = null)
    {
        ArgumentNullException.ThrowIfNull(fromAdapter);
        ArgumentNullException.ThrowIfNull(toAdapter);
        FromAdapter = fromAdapter;
        ToAdapter = toAdapter;
        _release = release;
        RunInTerminal = runInTerminal;
    }

    public Stream FromAdapter { get; }

    public Stream ToAdapter { get; }

    /// <summary>The session's <c>runInTerminal</c> handler, or null to use the manager's.</summary>
    public Func<RunInTerminalRequest, OperationResult<int>>? RunInTerminal { get; }

    /// <summary>
    /// Starts the adapter as an owned child process that speaks DAP over its stdin and stdout. Its stderr is read
    /// and discarded, so an adapter that logs there never blocks on a full pipe. Disposing the connection kills
    /// the process and every descendant it started.
    /// </summary>
    public static OperationResult<DebugAdapterConnection> StartProcess(ProcessSpec spec)
    {
        var started = ProcessLauncher.Start(spec);
        if (!started.IsSuccess)
        {
            return started.Error;
        }

        var process = started.Value;
        var listening = new CancellationTokenSource();
        var draining = DiscardAsync(process.StandardError.BaseStream, listening.Token);
        return OperationResult.Success(new DebugAdapterConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, async () =>
        {
            await process.TerminateTreeAsync().ConfigureAwait(false);

            // The tree is gone, so stderr is at end-of-file; cancelling covers a process that escaped the tree
            // and still holds the pipe.
            await listening.CancelAsync().ConfigureAwait(false);
            await draining.ConfigureAwait(false);
            listening.Dispose();
            process.Dispose();
        }));
    }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _release, null)?.Invoke() ?? ValueTask.CompletedTask;

    private static async Task DiscardAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            await stream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The adapter is gone or this side stopped listening: nothing is left to discard.
        }
    }
}

/// <summary>A debug session owned by a <see cref="DebugSessionManager"/>, under the id that addresses it.</summary>
/// <param name="Id">Stable for the lifetime of the manager and never reused (<c>debug-1</c>, <c>debug-2</c>, …).</param>
/// <param name="Watches">The watch expressions of this session, shared by every client; disposed when the session ends.</param>
public sealed record ManagedDebugSession(string Id, DebugSession Session, WatchList Watches);

/// <summary>
/// Owns the debug sessions that run side by side (e.g. a backend and a frontend), each with its own adapter,
/// addressed by a stable id. Thread-safe.
/// <para>
/// A session is listed from the moment its adapter is connected (state <c>Starting</c>) until it has ended. It
/// ends when it is terminated here, when its start fails, when the adapter reports <c>terminated</c> or when the
/// adapter exits. Ending a session never touches another one: the adapter is asked to <c>disconnect</c> (DAP 1.71
/// "Debug session end": the request that ends the debug session and shuts the adapter down; a launched debuggee is
/// terminated, an attached one is left running), waited for at most the disconnect timeout, then the connection is
/// closed and the adapter released through <see cref="DebugAdapterConnection.DisposeAsync"/>.
/// </para>
/// <para>
/// One session is the <see cref="Active"/> one, the default target of debug commands: the first session started,
/// until <see cref="Activate"/> selects another; when it ends, the most recently started remaining session.
/// </para>
/// </summary>
public sealed partial class DebugSessionManager : IAsyncDisposable
{
    private static readonly TimeSpan DefaultDisconnectTimeout = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private readonly DebugAdapterStarter _startAdapter;
    private readonly DebugSessionOptions _options;
    private readonly TimeSpan _disconnectTimeout;
    private readonly Func<EvaluationPermission> _watchPermission;
    private Entry? _active;
    private long _lastId;
    private bool _disposed;

    /// <param name="startAdapter">Starts the adapter of each session.</param>
    /// <param name="options">Applied to every session.</param>
    /// <param name="disconnectTimeout">
    /// How long an ending session waits for the adapter to answer <c>disconnect</c> before the adapter is released
    /// regardless (default 5 s).
    /// </param>
    /// <param name="watchPermission">
    /// Read before every watch evaluation round of every session (<see cref="WatchList"/>). Without it watches are
    /// read-only: they are evaluated only by a permission that grants execution.
    /// </param>
    public DebugSessionManager(
        DebugAdapterStarter startAdapter,
        DebugSessionOptions? options = null,
        TimeSpan? disconnectTimeout = null,
        Func<EvaluationPermission>? watchPermission = null)
    {
        ArgumentNullException.ThrowIfNull(startAdapter);
        _startAdapter = startAdapter;
        _options = options ?? new DebugSessionOptions();
        _disconnectTimeout = disconnectTimeout ?? DefaultDisconnectTimeout;
        _watchPermission = watchPermission ?? (() => EvaluationPermission.ReadOnly);
        Events = new EventStream<DebugEvent>(EventCapacity, _options.Time);
    }

    /// <summary>Most lifecycle events the stream retains; older ones are reported as lost to a reader that fell behind.</summary>
    public const int EventCapacity = 1024;

    /// <summary>
    /// Every session's state transitions, in order, with sequence cursors (<see cref="EventStream{T}"/>). Published on the
    /// thread that caused the transition, under the session's lock, so publishing never calls back into the session.
    /// </summary>
    public EventStream<DebugEvent> Events { get; }

    /// <summary>
    /// Raised after the set of sessions or the active session changed, on the thread that caused the change.
    /// Handlers must not block.
    /// </summary>
    public event Action? Changed;

    /// <summary>The session debug commands address by default, or null when there is none.</summary>
    public ManagedDebugSession? Active
    {
        get
        {
            lock (_gate)
            {
                return _active?.Session;
            }
        }
    }

    /// <summary>
    /// Starts the adapter for <paramref name="configuration"/> and a debug session on it
    /// (<see cref="DebugSession.StartAsync"/>). A failed start leaves no session behind and its adapter is released
    /// before this returns; the error is the adapter starter's or the session's. Terminating the session or
    /// disposing the manager while it starts fails the start as <c>cancelled</c> (details <c>reason=terminated</c>).
    /// A disposed manager starts nothing (<c>invalid_state</c>, details <c>reason=disposed</c>).
    /// </summary>
    public Task<OperationResult<ManagedDebugSession>> StartAsync(
        DebugConfiguration configuration,
        IReadOnlyList<SourceBreakpoints>? breakpoints = null,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(configuration, breakpoints, store: null, cancellationToken);

    /// <summary>
    /// Starts a session that follows <paramref name="store"/>: its enabled breakpoints are set before
    /// <c>configurationDone</c>, and every later change of the store is sent to the adapter. A restart
    /// (<see cref="RestartAsync"/>) of the session starts again with the same store.
    /// </summary>
    public Task<OperationResult<ManagedDebugSession>> StartAsync(
        DebugConfiguration configuration,
        BreakpointStore store,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return StartCoreAsync(configuration, DebugSession.SourceBreakpointsOf(store), store, cancellationToken);
    }

    /// <summary>
    /// Restarts the session <paramref name="sessionId"/>; a terminated session is started again the same way. With
    /// <c>supportsRestartRequest</c> and a running or stopped session, the adapter restarts the debuggee in the same
    /// session (<see cref="DebugSession.RestartAdapterAsync"/>). Otherwise the session is ended as
    /// <see cref="TerminateAsync"/> ends it, and a new session with a new adapter starts with the same configuration,
    /// marked as a restart (<see cref="DebugConfiguration.ForRestart"/>), and the same breakpoints: those of the
    /// breakpoint store the session followed, which the new session follows too, or else those it started with.
    /// The result is the session that now debugs: the same one, or the new one with a new id. Fails with the
    /// start's error when the new session cannot start.
    /// </summary>
    public async Task<OperationResult<ManagedDebugSession>> RestartAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        Entry entry;
        ManagedDebugSession managed;
        lock (_gate)
        {
            if (_disposed)
            {
                return DisposedError();
            }

            var found = Find(sessionId);
            if (found?.Session is not { } listed)
            {
                return UnknownSession(sessionId);
            }

            // One restart at a time per session: a second call would otherwise start a second adapter for it.
            if (found.Restarting)
            {
                return RestartRefused("restarting", $"The debug session '{sessionId}' is already restarting.");
            }

            found.Restarting = true;
            entry = found;
            managed = listed;
        }

        try
        {
            return await RestartEntryAsync(entry, managed, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                entry.Restarting = false;
            }
        }
    }

    private async Task<OperationResult<ManagedDebugSession>> RestartEntryAsync(Entry entry, ManagedDebugSession managed, CancellationToken cancellationToken)
    {
        var session = managed.Session;
        var state = session.State;
        if (state == DebugSessionState.Starting)
        {
            return RestartRefused("starting", $"The debug session '{entry.Id}' is still starting.");
        }

        var configuration = session.Configuration.ForRestart();
        if (state is DebugSessionState.Running or DebugSessionState.Stopped && session.Capabilities.Supports(DapCapability.SupportsRestartRequest))
        {
            var restarted = await session.RestartAdapterAsync(configuration, cancellationToken).ConfigureAwait(false);
            return restarted.IsSuccess ? OperationResult.Success(managed) : restarted.Error;
        }

        bool wasActive;
        lock (_gate)
        {
            wasActive = _active == entry;
        }

        var store = session.Store;
        var breakpoints = store is null ? entry.Breakpoints : DebugSession.SourceBreakpointsOf(store);
        var expressions = managed.Watches.Watches.Select(watch => watch.Expression).ToArray();
        await TerminateAsync(entry.Id).ConfigureAwait(false);
        var started = await StartCoreAsync(configuration, breakpoints, store, cancellationToken).ConfigureAwait(false);

        // The watch expressions carry over with the breakpoints; their ids are new. An expression is refused only
        // while the workspace is untrusted, when it could not be evaluated either.
        if (started.IsSuccess)
        {
            foreach (var expression in expressions)
            {
                _ = started.Value.Watches.Add(expression);
            }
        }

        // Ending the old session selects another one; the session that replaces the active one becomes active.
        if (started.IsSuccess && wasActive)
        {
            _ = Activate(started.Value.Id);
        }

        return started;
    }

    private async Task<OperationResult<ManagedDebugSession>> StartCoreAsync(
        DebugConfiguration configuration,
        IReadOnlyList<SourceBreakpoints>? breakpoints,
        BreakpointStore? store,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Entry entry;
        lock (_gate)
        {
            if (_disposed)
            {
                return DisposedError();
            }

            entry = new Entry(string.Create(CultureInfo.InvariantCulture, $"debug-{++_lastId}"));
            _entries.Add(entry);
        }

        var started = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entry.Cancellation.Token);
            var result = await ConnectAndStartAsync(entry, configuration, breakpoints, store, linked.Token).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                started = true;
                return OperationResult.Success(entry.Session!);
            }

            return entry.TerminationRequested.Task.IsCompleted ? TerminatedWhileStarting(configuration) : result.Error;
        }
        finally
        {
            entry.StartCompleted.TrySetResult();
            if (!started)
            {
                await EndAsync(entry, requested: false).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The sessions in the order they were started, including those still starting.</summary>
    public IReadOnlyList<ManagedDebugSession> List()
    {
        lock (_gate)
        {
            var sessions = new List<ManagedDebugSession>(_entries.Count);
            foreach (var entry in _entries)
            {
                if (entry.Session is { } session)
                {
                    sessions.Add(session);
                }
            }

            return sessions;
        }
    }

    /// <summary>The session with this id; <c>not_found</c> (details <c>reason=unknown_session</c>) once it has ended.</summary>
    public OperationResult<ManagedDebugSession> Get(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        lock (_gate)
        {
            if (Find(sessionId) is { Session: { } managed })
            {
                return OperationResult.Success(managed);
            }
        }

        return UnknownSession(sessionId);
    }

    /// <summary>Makes the session the <see cref="Active"/> one.</summary>
    public OperationResult<Unit> Activate(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        lock (_gate)
        {
            if (Find(sessionId) is not { } entry)
            {
                return UnknownSession(sessionId);
            }

            if (_active == entry)
            {
                return OperationResult.Success();
            }

            _active = entry;
        }

        Changed?.Invoke();
        return OperationResult.Success();
    }

    /// <summary>
    /// Ends one session and releases its adapter; the other sessions are not touched. Completes once the adapter
    /// has been released. A session that is still starting fails its start.
    /// </summary>
    public async Task<OperationResult<Unit>> TerminateAsync(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        Task ending;
        lock (_gate)
        {
            if (Find(sessionId) is not { } entry)
            {
                return UnknownSession(sessionId);
            }

            ending = EndAsync(entry, requested: true);
        }

        await ending.ConfigureAwait(false);
        return OperationResult.Success();
    }

    /// <summary>
    /// Ends every session, concurrently, including those whose adapter is still being started, and keeps the manager
    /// usable for new ones. A session that is still starting fails its start as <c>cancelled</c>. Completes once every
    /// adapter has been released.
    /// </summary>
    public Task TerminateAllAsync()
    {
        Task[] ending;
        lock (_gate)
        {
            ending = new Task[_entries.Count];
            for (var index = 0; index < ending.Length; index++)
            {
                ending[index] = EndAsync(_entries[index], requested: true);
            }
        }

        return Task.WhenAll(ending);
    }

    /// <summary>
    /// Ends every session as <see cref="TerminateAllAsync"/> does, and refuses new ones. Completes once every adapter
    /// has been released.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        await TerminateAllAsync().ConfigureAwait(false);
    }

    private async Task<OperationResult<DebugSessionStart>> ConnectAndStartAsync(
        Entry entry,
        DebugConfiguration configuration,
        IReadOnlyList<SourceBreakpoints>? breakpoints,
        BreakpointStore? store,
        CancellationToken cancellationToken)
    {
        entry.Breakpoints = breakpoints;
        OperationResult<DebugAdapterConnection> connected;
        try
        {
            connected = await _startAdapter(configuration, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new OperationError(ErrorCodes.Cancelled, $"Starting the debug adapter for '{configuration.Name}' was cancelled.");
        }

        if (!connected.IsSuccess)
        {
            return connected.Error;
        }

        DebugSession session;
        lock (_gate)
        {
            entry.Connection = connected.Value;
            if (entry.Ending is not null)
            {
                // Terminated while the adapter was being started; the end releases the adapter that came up late.
                return TerminatedWhileStarting(configuration);
            }

            var options = entry.Connection.RunInTerminal is { } runInTerminal ? _options with { RunInTerminal = runInTerminal } : _options;
            session = new DebugSession(entry.Connection.FromAdapter, entry.Connection.ToAdapter, configuration, options);
            var watches = new WatchList(session, _watchPermission, ct => TopFrameAsync(session, ct));
            entry.Session = new ManagedDebugSession(entry.Id, session, watches);
            _active ??= entry;
        }

        // Before the start, so that changes made while it runs are sent too.
        if (store is not null)
        {
            session.UseBreakpoints(store);
        }

        // Raised on the session's read loop with its lock held, so the end runs elsewhere (EndAsync).
        session.StateChanged += change =>
        {
            Events.Publish(new DebugEvent(entry.Id, change.Current, change.Trigger));
            if (change.Current == DebugSessionState.Terminated)
            {
                _ = EndAsync(entry, requested: false);
            }
        };
        Changed?.Invoke();
        return await session.StartAsync(breakpoints, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends the entry once; every caller gets the same task.</summary>
    private Task EndAsync(Entry entry, bool requested)
    {
        lock (_gate)
        {
            if (requested)
            {
                entry.TerminationRequested.TrySetResult();
            }

            return entry.Ending ??= Task.Run(() => RunEndAsync(entry));
        }
    }

    private async Task RunEndAsync(Entry entry)
    {
        // A session that ended by itself lets its start report first (a launched program may run to completion
        // before the adapter answers launch); one that is being terminated does not wait for that.
        await Task.WhenAny(entry.StartCompleted.Task, entry.TerminationRequested.Task).ConfigureAwait(false);
        var session = entry.Session?.Session;
        entry.Session?.Watches.Dispose();
        try
        {
            if (session is not null)
            {
                // Best effort: the answers do not matter, and an adapter that is gone or was never initialized is
                // not contacted at all.
                await session.EndDebuggingAsync(_disconnectTimeout).ConfigureAwait(false);
            }

            await entry.Cancellation.CancelAsync().ConfigureAwait(false);
            await entry.StartCompleted.Task.ConfigureAwait(false);
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            if (entry.Connection is { } connection)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            entry.Cancellation.Dispose();
            lock (_gate)
            {
                _entries.Remove(entry);
                if (_active == entry)
                {
                    _active = NewestLive();
                }
            }

            Changed?.Invoke();
        }
    }

    /// <summary>
    /// The top frame of the thread of the session's latest stop: the frame watches are evaluated in unless the owner
    /// selects another. Null when there is no stop with a thread or the stack is empty.
    /// </summary>
    private static async Task<OperationResult<StackFrameHandle?>> TopFrameAsync(DebugSession session, CancellationToken cancellationToken)
    {
        if (session.LastStop?.ThreadId is not { } threadId)
        {
            return OperationResult.Success<StackFrameHandle?>(null);
        }

        var page = await session.StackTraceAsync(threadId, 0, 1, cancellationToken).ConfigureAwait(false);
        if (page.Error is { } error)
        {
            return error;
        }

        return OperationResult.Success<StackFrameHandle?>(page.Value.Frames.Count == 0 ? null : page.Value.Frames[0].Handle);
    }

    /// <summary>The listed session with this id. Call with the lock held.</summary>
    private Entry? Find(string sessionId)
    {
        foreach (var entry in _entries)
        {
            if (entry.Session is not null && entry.Id == sessionId)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>The most recently started session that is not ending. Call with the lock held.</summary>
    private Entry? NewestLive()
    {
        for (var index = _entries.Count - 1; index >= 0; index--)
        {
            if (_entries[index] is { Session: not null, Ending: null } entry)
            {
                return entry;
            }
        }

        return null;
    }

    private static OperationError TerminatedWhileStarting(DebugConfiguration configuration) =>
        new(ErrorCodes.Cancelled, $"Debug session '{configuration.Name}' was terminated while it was starting.", new Dictionary<string, string>
        {
            ["reason"] = "terminated",
        });

    private static OperationError DisposedError() =>
        new(ErrorCodes.InvalidState, "The debug session manager has been disposed.", new Dictionary<string, string>
        {
            ["reason"] = "disposed",
        });

    private static OperationError RestartRefused(string reason, string message) =>
        new(ErrorCodes.InvalidState, message, new Dictionary<string, string>
        {
            ["reason"] = reason,
        });

    private static OperationError UnknownSession(string sessionId) =>
        new(ErrorCodes.NotFound, $"There is no debug session '{sessionId}'.", new Dictionary<string, string>
        {
            ["reason"] = "unknown_session",
            ["sessionId"] = sessionId,
        });

    /// <summary>
    /// One started adapter and its session. <see cref="Session"/>, <see cref="Connection"/> and
    /// <see cref="Ending"/> are written with the manager's lock held.
    /// </summary>
    private sealed class Entry(string id)
    {
        public string Id { get; } = id;

        /// <summary>Cancels a start that is still in flight when the entry ends.</summary>
        public CancellationTokenSource Cancellation { get; } = new();

        /// <summary>Completed when <see cref="StartAsync"/> has finished starting, successfully or not.</summary>
        public TaskCompletionSource StartCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completed when the end was asked for (terminate, dispose) rather than the session's own.</summary>
        public TaskCompletionSource TerminationRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DebugAdapterConnection? Connection { get; set; }

        /// <summary>True while a restart of this session is in flight; a second restart is refused until it ends.</summary>
        public bool Restarting { get; set; }

        /// <summary>The breakpoints the session was started with; a restart without a store starts with them again.</summary>
        public IReadOnlyList<SourceBreakpoints>? Breakpoints { get; set; }

        /// <summary>Null until the adapter is connected; the entry is listed from then on.</summary>
        public ManagedDebugSession? Session { get; set; }

        public Task? Ending { get; set; }
    }
}
