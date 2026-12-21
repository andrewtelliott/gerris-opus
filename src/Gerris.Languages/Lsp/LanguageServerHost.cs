using System.Globalization;
using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Providers;
using Gerris.Platform.Processes;

namespace Gerris.Languages.Lsp;

/// <summary>Lifecycle policy of <see cref="LanguageServerHost"/>.</summary>
public sealed record LanguageServerHostOptions
{
    /// <summary>How long a server nobody holds keeps running, so closing and reopening a file does not restart it.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Restarts allowed after unexpected exits within <see cref="RestartWindow"/>; one more exit is a crash loop.</summary>
    public int MaxRestarts { get; init; } = 4;

    /// <summary>The period over which unexpected exits count against <see cref="MaxRestarts"/>.</summary>
    public TimeSpan RestartWindow { get; init; } = TimeSpan.FromMinutes(3);
}

/// <summary>A hold on a shared language server. Disposing it (once counts) lets the server stop when nobody else holds it.</summary>
public sealed class LanguageServerLease : IDisposable
{
    private readonly LanguageServerHost _host;
    private LanguageServerHost.Run? _run;

    internal LanguageServerLease(LanguageServerHost host, LanguageServerHost.Run run, LanguageServerProcess process)
    {
        _host = host;
        _run = run;
        Process = process;
    }

    /// <summary>
    /// The server this lease holds. It can exit while leased (a crash, or its workspace closing): watch
    /// <see cref="LanguageServerProcess.Exited"/>, then dispose the lease and acquire again.
    /// </summary>
    public LanguageServerProcess Process { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _run, null) is { } run)
        {
            _host.Release(run);
        }
    }

    /// <summary>
    /// Gives the lease back once the server has been told to shut down. The server is stopped: no later acquire is handed
    /// this process, and its exit is expected, so it does not count as a crash. The next acquire starts a fresh process.
    /// </summary>
    public void Retire()
    {
        if (Interlocked.Exchange(ref _run, null) is { } run)
        {
            _host.Release(run, retire: true);
        }
    }
}

/// <summary>
/// Owns every language server process (G-111).
/// <list type="bullet">
/// <item><b>Start on demand, shared.</b> <see cref="AcquireAsync"/> resolves the command through
/// <see cref="ProviderExecutableResolver"/> (so its refusals, such as <c>permission_denied</c> for an untrusted
/// workspace, pass through) and starts the server on first use. Acquires that resolve to the same executable,
/// arguments and environment in the same workspace share one process, whichever language asked.</item>
/// <item><b>Idle stop.</b> When the last lease is released the server keeps running for
/// <see cref="LanguageServerHostOptions.IdleTimeout"/>, then its process tree is killed.</item>
/// <item><b>Workspace close.</b> <see cref="CloseWorkspaceAsync"/> stops the workspace's servers, leased or not.</item>
/// <item><b>Failure.</b> An exit nobody asked for marks the server failed; the next acquire restarts it. More than
/// <see cref="LanguageServerHostOptions.MaxRestarts"/> such exits within
/// <see cref="LanguageServerHostOptions.RestartWindow"/> refuse with <c>provider_failure</c>
/// (<c>reason = crash_loop</c>) until the window has passed. A server that cannot be launched at all is
/// <c>provider_unavailable</c> (<c>reason = start_failed</c>).</item>
/// <item><b>Dispose</b> kills every process tree and returns once all have exited.</item>
/// </list>
/// Thread-safe. Executable resolution (a few file-system probes) runs on the calling thread; launching and killing
/// run on the thread pool.
/// </summary>
public sealed class LanguageServerHost : IAsyncDisposable, IDisposable
{
    public const string CrashLoop = "crash_loop";
    public const string StartFailed = "start_failed";

    private const int MaxErrorBytes = 64 * 1024;

    private readonly LanguageServerHostOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<ProcessSpec, OperationResult<OwnedProcess>> _start;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Server> _servers = new(StringComparer.Ordinal);
    private readonly HashSet<Run> _stopping = [];
    private bool _disposed;

    /// <param name="options">Lifecycle policy; the defaults when null.</param>
    /// <param name="time">Clock for the idle timer and the restart window; the system clock when null.</param>
    /// <param name="start">Starts a resolved command; <see cref="ProcessLauncher.Start"/> when null.</param>
    public LanguageServerHost(
        LanguageServerHostOptions? options = null,
        TimeProvider? time = null,
        Func<ProcessSpec, OperationResult<OwnedProcess>>? start = null)
    {
        _options = options ?? new LanguageServerHostOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.IdleTimeout, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.RestartWindow, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MaxRestarts, nameof(options));
        _time = time ?? TimeProvider.System;
        _start = start ?? ProcessLauncher.Start;
    }

    /// <summary>
    /// Takes a lease on the server that <paramref name="command"/> names for <paramref name="workspace"/>, starting
    /// it when it is not running. Fails with the resolver's error, <c>provider_unavailable</c> when the process does
    /// not start, <c>provider_failure</c> in a crash loop, <c>cancelled</c> when the token fires or the server is
    /// stopped while it starts, and <c>invalid_state</c> once the host is disposed.
    /// </summary>
    /// <param name="command">The language definition's <see cref="LanguageDefinition.LanguageServer"/> command.</param>
    /// <param name="origin">The definition's <see cref="LanguageDefinition.Origin"/>.</param>
    /// <param name="workspace">The workspace the server will serve, and whether it is trusted.</param>
    /// <param name="cancellationToken">Stops waiting for the start; a start already under way still completes.</param>
    public async Task<OperationResult<LanguageServerLease>> AcquireAsync(
        ProviderCommand command,
        DefinitionOrigin origin,
        ProviderWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var resolved = ProviderExecutableResolver.Resolve(command, origin, workspace);
        if (!resolved.IsSuccess)
        {
            return OperationResult<LanguageServerLease>.Failure(resolved.Error);
        }

        var reserved = Reserve(resolved.Value, RootKey(workspace.Root));
        if (!reserved.IsSuccess)
        {
            return OperationResult<LanguageServerLease>.Failure(reserved.Error);
        }

        var run = reserved.Value;
        OperationResult<LanguageServerProcess> started;
        try
        {
            started = await run.Started.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Release(run);
            return OperationResult<LanguageServerLease>.Failure(ErrorCodes.Cancelled, "Waiting for the language server to start was cancelled.");
        }

        if (!started.IsSuccess)
        {
            Release(run);
            return OperationResult<LanguageServerLease>.Failure(started.Error);
        }

        if (IsStopped(run))
        {
            Release(run);
            return OperationResult<LanguageServerLease>.Failure(
                ErrorCodes.Cancelled,
                $"The language server '{started.Value.Executable}' was stopped before it could be used.",
                new Dictionary<string, string> { ["reason"] = "stopped", ["command"] = started.Value.Executable });
        }

        return OperationResult.Success(new LanguageServerLease(this, run, started.Value));
    }

    /// <summary>
    /// Stops every server of the workspace at <paramref name="root"/>, leased or not, and returns once their process
    /// trees have exited. Outstanding leases see <see cref="LanguageServerProcess.Exited"/> complete.
    /// </summary>
    public Task CloseWorkspaceAsync(WorkspaceRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var rootKey = RootKey(root);
        lock (_gate)
        {
            foreach (var server in _servers.Values.Where(s => s.RootKey == rootKey).ToArray())
            {
                if (server.Run is { } run)
                {
                    Detach(run);
                }

                _servers.Remove(server.Key);
            }

            // Includes idle stops of this workspace that were already under way.
            return Task.WhenAll(_stopping.Where(r => r.Server.RootKey == rootKey).Select(r => r.Stopping!));
        }
    }

    /// <summary>
    /// Stops the server <paramref name="command"/> resolves to in <paramref name="workspace"/> and forgets its crash history,
    /// so the next <see cref="AcquireAsync"/> starts a fresh process even when the server was refused as a crash loop.
    /// Leases on the stopped process see it exit. Returns once the old process has exited, or at once when none ran.
    /// </summary>
    public async Task<OperationResult<Unit>> RestartAsync(ProviderCommand command, DefinitionOrigin origin, ProviderWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var resolved = ProviderExecutableResolver.Resolve(command, origin, workspace);
        if (!resolved.IsSuccess)
        {
            return OperationResult<Unit>.Failure(resolved.Error);
        }

        var key = ServerKey(RootKey(workspace.Root), resolved.Value);
        Task? stopping = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The language server host is closed.", new Dictionary<string, string> { ["reason"] = "disposed" });
            }

            if (_servers.Remove(key, out var server) && server.Run is { } run)
            {
                Detach(run);
                stopping = run.Stopping;
            }
        }

        if (stopping is not null)
        {
            await stopping.ConfigureAwait(false);
        }

        return OperationResult.Success(Unit.Value);
    }

    public ValueTask DisposeAsync() => new(Shutdown());

    /// <summary>Blocks until every process tree has exited.</summary>
    public void Dispose() => Shutdown().GetAwaiter().GetResult();

    internal void Release(Run run, bool retire = false)
    {
        LanguageServerProcess? finished;
        lock (_gate)
        {
            if (retire && run.Server.Run == run)
            {
                Detach(run);
            }

            if (--run.Leases > 0)
            {
                return;
            }

            if (run.Server.Run == run)
            {
                var idle = run;
                var version = ++idle.IdleVersion;
                idle.IdleTimer = _time.CreateTimer(_ => OnIdle(idle, version), null, _options.IdleTimeout, Timeout.InfiniteTimeSpan);
                return;
            }

            finished = run.Finished;
        }

        finished?.Dispose();
    }

    private static string RootKey(WorkspaceRoot root) => root.Rules.Key(root.Path);

    /// <summary>What decides sharing: the workspace plus everything that shapes the process (NUL cannot occur in any part).</summary>
    private static string ServerKey(string rootKey, ProcessSpec spec)
    {
        var key = new StringBuilder(rootKey).Append('\0').Append(spec.Executable)
            .Append('\0').Append(spec.Arguments.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var argument in spec.Arguments)
        {
            key.Append('\0').Append(argument);
        }

        if (spec.Environment is { } environment)
        {
            foreach (var (name, value) in environment.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                key.Append('\0').Append(name).Append('\0').Append(value);
            }
        }

        return key.ToString();
    }

    /// <summary>Counts the caller in on the server's current run, beginning a new run when there is none.</summary>
    private OperationResult<Run> Reserve(ProcessSpec spec, string rootKey)
    {
        var key = ServerKey(rootKey, spec);
        lock (_gate)
        {
            if (_disposed)
            {
                return OperationResult<Run>.Failure(
                    ErrorCodes.InvalidState,
                    "The language server host is closed.",
                    new Dictionary<string, string> { ["reason"] = "disposed" });
            }

            if (!_servers.TryGetValue(key, out var server))
            {
                server = new Server(key, rootKey);
                _servers.Add(key, server);
            }

            if (server.Run is not { } run)
            {
                while (server.Crashes.TryPeek(out var crashedAt) && _time.GetElapsedTime(crashedAt) >= _options.RestartWindow)
                {
                    server.Crashes.Dequeue();
                }

                if (server.Crashes.Count > _options.MaxRestarts)
                {
                    return OperationResult<Run>.Failure(
                        ErrorCodes.ProviderFailure,
                        $"The language server '{spec.Executable}' exited unexpectedly {server.Crashes.Count} times (last exit code {server.LastExitCode}) and is not restarted again for now.",
                        new Dictionary<string, string>
                        {
                            ["reason"] = CrashLoop,
                            ["command"] = spec.Executable,
                            ["exitCode"] = server.LastExitCode.ToString(CultureInfo.InvariantCulture),
                        });
                }

                var launching = new Run(server);
                var launchSpec = spec;
                server.Run = run = launching;
                _ = Task.Run(() => Launch(launching, launchSpec));
            }

            run.Leases++;
            CancelIdle(run);
            return OperationResult.Success(run);
        }
    }

    private void Launch(Run run, ProcessSpec spec)
    {
        OperationResult<OwnedProcess> started;
        try
        {
            started = _start(spec);
        }
        catch (Exception exception)
        {
            // Whatever the launcher throws, the acquirers waiting on this run must get an answer.
            started = OperationResult<OwnedProcess>.Failure(OperationError.FromException(exception));
        }

        if (!started.IsSuccess)
        {
            lock (_gate)
            {
                if (run.Server.Run == run)
                {
                    run.Server.Run = null;
                    CancelIdle(run);
                }
            }

            run.Started.SetResult(OperationResult<LanguageServerProcess>.Failure(
                ErrorCodes.ProviderUnavailable,
                $"The language server '{spec.Executable}' could not be started: {started.Error.Message}",
                new Dictionary<string, string> { ["reason"] = StartFailed, ["command"] = spec.Executable, ["cause"] = started.Error.Code }));
            return;
        }

        var process = new LanguageServerProcess(started.Value, MaxErrorBytes);
        run.Started.SetResult(OperationResult.Success(process));
        process.Watch(exitCode => OnExited(run, process, exitCode));
    }

    private void OnExited(Run run, LanguageServerProcess process, int exitCode)
    {
        lock (_gate)
        {
            if (run.Stopping is not null)
            {
                return; // Gerris stopped it; Terminate finishes the run.
            }

            var server = run.Server;
            server.Run = null;
            CancelIdle(run);
            server.Crashes.Enqueue(_time.GetTimestamp());
            server.LastExitCode = exitCode;
            run.Finished = process;
            if (run.Leases > 0)
            {
                return; // Lease holders may still be reading its last output; the last release disposes it.
            }
        }

        process.Dispose();
    }

    private void OnIdle(Run run, int version)
    {
        lock (_gate)
        {
            if (run.Server.Run != run || run.IdleVersion != version)
            {
                return; // Acquired again, crashed or stopped since the timer was set.
            }

            Detach(run);
            _servers.Remove(run.Server.Key);
        }
    }

    private bool IsStopped(Run run)
    {
        lock (_gate)
        {
            return run.Stopping is not null;
        }
    }

    /// <summary>Caller holds the gate.</summary>
    private void CancelIdle(Run run)
    {
        run.IdleVersion++;
        run.IdleTimer?.Dispose();
        run.IdleTimer = null;
    }

    /// <summary>
    /// Takes a live run off its server and starts killing it (once it has finished starting). Caller holds the gate.
    /// From here on the run's exit is expected, and acquirers still waiting on its start are turned away.
    /// </summary>
    private void Detach(Run run)
    {
        run.Server.Run = null;
        CancelIdle(run);
        run.Stopping = Task.Run(() => TerminateAsync(run));
        _stopping.Add(run);
    }

    private async Task TerminateAsync(Run run)
    {
        try
        {
            var started = await run.Started.Task.ConfigureAwait(false);
            if (!started.IsSuccess)
            {
                return;
            }

            var process = started.Value;
            await process.TerminateAsync().ConfigureAwait(false);
            if (Finish(run, process))
            {
                process.Dispose();
            }
        }
        finally
        {
            Forget(run);
        }
    }

    /// <summary>Records that the stopped process is gone; true when no lease is left to read from it.</summary>
    private bool Finish(Run run, LanguageServerProcess process)
    {
        lock (_gate)
        {
            run.Finished = process;
            return run.Leases == 0;
        }
    }

    private void Forget(Run run)
    {
        lock (_gate)
        {
            _stopping.Remove(run);
        }
    }

    private Task Shutdown()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var server in _servers.Values)
            {
                if (server.Run is { } run)
                {
                    Detach(run);
                }
            }

            _servers.Clear();
            return Task.WhenAll(_stopping.Select(r => r.Stopping!));
        }
    }

    /// <summary>One shareable server: a command in a workspace, across the processes that have run for it.</summary>
    internal sealed class Server(string key, string rootKey)
    {
        public string Key { get; } = key;

        public string RootKey { get; } = rootKey;

        /// <summary>The run acquirers join: starting or running. Null when not started, crashed or stopped.</summary>
        public Run? Run { get; set; }

        /// <summary>Clock timestamps of unexpected exits inside the restart window.</summary>
        public Queue<long> Crashes { get; } = new();

        public int LastExitCode { get; set; }
    }

    /// <summary>One process started for a <see cref="Server"/>, from launch to the release of its last lease.</summary>
    internal sealed class Run(Server server)
    {
        public Server Server { get; } = server;

        public TaskCompletionSource<OperationResult<LanguageServerProcess>> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Leases plus acquirers waiting for the start.</summary>
        public int Leases { get; set; }

        public ITimer? IdleTimer { get; set; }

        /// <summary>Bumped whenever the idle timer is set or cancelled, so a callback that lost the race does nothing.</summary>
        public int IdleVersion { get; set; }

        /// <summary>The kill Gerris requested; null while the run is live or after it crashed.</summary>
        public Task? Stopping { get; set; }

        /// <summary>The exited process, kept open until the last lease is released.</summary>
        public LanguageServerProcess? Finished { get; set; }
    }
}
