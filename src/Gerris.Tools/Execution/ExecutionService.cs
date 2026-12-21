using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.Tools.Terminals;

namespace Gerris.Tools.Execution;

/// <summary>The fixed dependency commands the host may request; each is a single declared tool invocation.</summary>
public enum DependencyAction
{
    DotnetClean,
    DotnetRestore,
    NpmInstall,
    NpmCi,
}

/// <summary>
/// Runs workspace commands as operations: start, observe, stop, and dispose. Every start takes the host's trust
/// decision for the workspace; untrusted requests fail with <c>permission_denied</c> and start nothing. The working
/// directory is resolved through <see cref="WorkspaceRoot"/> at each start. Only the operations' own process trees
/// are ever terminated.
/// </summary>
public sealed class ExecutionService : IDisposable
{
    /// <summary>Finished operations kept for inspection; the oldest finished one is dropped beyond this.</summary>
    public const int MaxRetainedOperations = 64;

    /// <summary>Operations that may run at once; each costs a process tree and output buffers.</summary>
    public const int MaxRunningOperations = 8;

    /// <summary>Output retained per operation; older output is dropped and reported as truncated.</summary>
    public const int MaxOutputBytes = 256 * 1024;

    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(30);

    /// <summary>How long a terminal-backed operation waits for new output before it checks again for a stop.</summary>
    private static readonly TimeSpan TerminalWait = TimeSpan.FromSeconds(1);

    /// <summary>How long a terminal-backed operation waits for the shell's exit code once its output has ended.</summary>
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

    private readonly WorkspaceRoot _root;
    private readonly Func<WorkspaceRoot, bool> _isTrusted;
    private readonly string _dotnetExecutable;
    private readonly string _npmExecutable;
    private readonly Lock _gate = new();
    private readonly List<ExecutionOperation> _operations = [];
    private int _lastId;
    private bool _disposed;

    /// <summary>
    /// Raised once for every operation that starts, after <see cref="Find"/> can return it and outside the service lock.
    /// Subscribers that need the operations already running call <see cref="List"/> after subscribing; an operation may
    /// then appear in both, so match by <see cref="ExecutionOperation.Id"/>. A throwing subscriber does not fail the start.
    /// </summary>
    public event Action<ExecutionOperation>? Started;

    /// <param name="root">The open workspace; commands run in directories resolved through it.</param>
    /// <param name="isTrusted">The host's execution trust decision, evaluated on every start.</param>
    /// <param name="dotnetExecutable">The program used for <see cref="DependencyAction.DotnetClean"/> and <see cref="DependencyAction.DotnetRestore"/>.</param>
    /// <param name="npmExecutable">The program used for <see cref="DependencyAction.NpmInstall"/> and <see cref="DependencyAction.NpmCi"/>.</param>
    public ExecutionService(WorkspaceRoot root, Func<WorkspaceRoot, bool> isTrusted, string dotnetExecutable = "dotnet", string npmExecutable = "npm")
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _isTrusted = isTrusted ?? throw new ArgumentNullException(nameof(isTrusted));
        _dotnetExecutable = dotnetExecutable;
        _npmExecutable = npmExecutable;
    }

    /// <summary>Starts a command from the workspace's execution file (<see cref="ExecutionConfigurationReader"/>), read at start.</summary>
    /// <returns><c>not_found</c> when no valid declared command has this id.</returns>
    public OperationResult<ExecutionOperation> StartDeclared(string commandId)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        if (!_isTrusted(_root))
        {
            return Untrusted();
        }

        var command = ExecutionConfigurationReader.Load(_root).Configuration.Commands.FirstOrDefault(c => c.Id == commandId);
        return command is null
            ? OperationResult<ExecutionOperation>.Failure(ErrorCodes.NotFound, $"No valid command with the id '{commandId}' is declared in {ExecutionConfiguration.FilePath}.")
            : Launch(command);
    }

    /// <summary>
    /// Starts <paramref name="command"/> as an operation and returns at once; output and the final state arrive on the
    /// operation. A program that cannot be launched yields a <c>Failed</c> operation with its error.
    /// </summary>
    /// <returns><c>permission_denied</c> when untrusted, <c>outside_workspace</c> or <c>not_found</c> for a bad working
    /// directory, <c>limit_exceeded</c> at <see cref="MaxRunningOperations"/>, <c>invalid_state</c> after disposal.</returns>
    public OperationResult<ExecutionOperation> Start(ExecutionCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return _isTrusted(_root) ? Launch(command) : Untrusted();
    }

    /// <summary>
    /// Starts <paramref name="command"/> in a new integrated-terminal session: the program runs in a pseudo-terminal, so
    /// text typed in the session reaches it, and its output and exit code are read from the session. Its argument
    /// array is passed as-is, never through a shell. Same trust and working-directory checks as <see cref="Start"/>.
    /// </summary>
    /// <returns><c>permission_denied</c> when untrusted, <c>invalid_argument</c> when the command is not an
    /// integrated-terminal command, <c>outside_workspace</c> or <c>not_found</c> for a bad working directory, and the
    /// terminal service's own errors (<c>limit_exceeded</c>, <c>not_found</c> for a missing program, …).</returns>
    public OperationResult<TerminalSession> StartInTerminal(ExecutionCommand command, TerminalService terminals)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(terminals);
        if (!_isTrusted(_root))
        {
            return OperationResult<TerminalSession>.Failure(ErrorCodes.PermissionDenied, "This workspace is not trusted for running commands; nothing was started.");
        }

        if (command.Console != ExecutionConsole.IntegratedTerminal)
        {
            return OperationResult<TerminalSession>.Failure(
                ErrorCodes.InvalidArgument, $"Command '{command.Id}' does not run in the integrated terminal; use Start.");
        }

        var spec = ResolveProcess(command);
        return spec.IsSuccess
            ? terminals.Create(new TerminalStartOptions(Shell: spec.Value, Title: command.Id), select: false)
            : OperationResult<TerminalSession>.Failure(spec.Error);
    }

    /// <summary>
    /// Starts the declared command <paramref name="commandId"/> in an integrated-terminal session and returns an
    /// operation that mirrors that session: its output is read from the session, its state follows the shell's exit,
    /// and <see cref="Stop"/> closes the session. Same lookup and trust rules as <see cref="StartDeclared"/>.
    /// </summary>
    /// <returns><c>not_found</c> when no valid declared command has this id, otherwise the errors of
    /// <see cref="StartInTerminal"/>, or <c>limit_exceeded</c> / <c>invalid_state</c> for the operation list.</returns>
    public OperationResult<ExecutionOperation> StartDeclaredInTerminal(string commandId, TerminalService terminals)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        ArgumentNullException.ThrowIfNull(terminals);
        if (!_isTrusted(_root))
        {
            return Untrusted();
        }

        var command = ExecutionConfigurationReader.Load(_root).Configuration.Commands.FirstOrDefault(c => c.Id == commandId);
        if (command is null)
        {
            return OperationResult<ExecutionOperation>.Failure(ErrorCodes.NotFound, $"No valid command with the id '{commandId}' is declared in {ExecutionConfiguration.FilePath}.");
        }

        var session = StartInTerminal(command, terminals);
        if (!session.IsSuccess)
        {
            return OperationResult<ExecutionOperation>.Failure(session.Error);
        }

        ExecutionOperation operation;
        lock (_gate)
        {
            if (_disposed)
            {
                session.Value.Close();
                return OperationResult<ExecutionOperation>.Failure(ErrorCodes.InvalidState, "The execution service is shut down.");
            }

            if (_operations.Count(o => o.IsRunning) >= MaxRunningOperations)
            {
                session.Value.Close();
                return OperationResult<ExecutionOperation>.Failure(
                    ErrorCodes.LimitExceeded, $"At most {MaxRunningOperations} operations can run at once; stop one first.");
            }

            operation = new ExecutionOperation("exec-" + (++_lastId).ToString(System.Globalization.CultureInfo.InvariantCulture), command.Id, MaxOutputBytes);
            _operations.Add(operation);
        }

        _ = MirrorTerminalAsync(operation, session.Value);
        return OperationResult.Success(operation);
    }

    /// <summary>
    /// Copies the session's output into the operation until the shell has exited or the operation is stopped, then
    /// sets the final state. Stopping closes the session, which ends the shell's process tree. Never throws.
    /// </summary>
    private async Task MirrorTerminalAsync(ExecutionOperation operation, TerminalSession session)
    {
        try
        {
            long cursor = 0;
            long totalBytes = 0;
            while (!operation.Token.IsCancellationRequested)
            {
                // Read the end flag before the page: output ends only once every byte is in the scrollback, so a page
                // read after seeing the end holds all of it.
                var ended = session.OutputEnded;
                var page = session.ReadOutput(cursor);
                if (!page.IsSuccess)
                {
                    break;
                }

                var completed = false;
                foreach (var line in page.Value.Lines)
                {
                    // An open line is returned again once it grows, so it is copied only when the output has ended.
                    if (line.End == TerminalLineEnd.Open && !ended)
                    {
                        continue;
                    }

                    completed |= line.End != TerminalLineEnd.Open;
                    operation.Append(new OutputChunk(OutputStream.Stdout, line.End == TerminalLineEnd.Newline ? line.Text + "\n" : line.Text));
                }

                cursor = page.Value.NextCursor;
                totalBytes = page.Value.TotalBytes;
                if (ended)
                {
                    break;
                }

                if (!completed)
                {
                    await session.WaitOutputAsync(cursor, totalBytes, TerminalWait, cancellationToken: operation.Token).ConfigureAwait(false);
                }
            }

            if (operation.Token.IsCancellationRequested || session.State == TerminalState.Closed)
            {
                session.Close();
                operation.Finish(ExecutionState.Cancelled, null, null);
            }
            else
            {
                var exitCode = await AwaitExitCodeAsync(session).ConfigureAwait(false);
                operation.Finish(
                    exitCode is { } code && code == 0 ? ExecutionState.Succeeded : ExecutionState.Failed,
                    exitCode,
                    exitCode is null ? new OperationError(ErrorCodes.Timeout, "The terminal session ended without reporting an exit code.") : null);
            }
        }
        catch (Exception exception)
        {
            operation.Finish(ExecutionState.Failed, null, OperationError.FromException(exception));
        }

        Retire();
        operation.Complete();
    }

    /// <summary>The shell's exit code once it has exited, or null when the session closed first or the wait timed out.</summary>
    private static async Task<int?> AwaitExitCodeAsync(TerminalSession session)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(TerminalSession _)
        {
            if (session.ExitCode is not null || session.State == TerminalState.Closed)
            {
                signal.TrySetResult();
            }
        }

        // Subscribed before the check: an exit that lands between the two is seen by the check.
        session.Changed += OnChanged;
        try
        {
            if (session.ExitCode is null && session.State != TerminalState.Closed)
            {
                await signal.Task.WaitAsync(ExitWait).ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            session.Changed -= OnChanged;
        }

        return session.ExitCode;
    }

    /// <summary>Starts one of the fixed dependency commands; nothing starts unless the request is trusted.</summary>
    public OperationResult<ExecutionOperation> StartDependencyAction(DependencyAction action, string? workingDirectory = null)
    {
        var command = action switch
        {
            DependencyAction.DotnetClean => Command("dotnet-clean", ExecutionCommandKind.Clean, _dotnetExecutable, workingDirectory, "clean"),
            DependencyAction.DotnetRestore => Command("dotnet-restore", ExecutionCommandKind.Restore, _dotnetExecutable, workingDirectory, "restore"),
            DependencyAction.NpmInstall => Command("npm-install", ExecutionCommandKind.Restore, _npmExecutable, workingDirectory, "install"),
            DependencyAction.NpmCi => Command("npm-ci", ExecutionCommandKind.Restore, _npmExecutable, workingDirectory, "ci"),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
        };
        return Start(command);
    }

    /// <summary>
    /// Requests termination of the operation's process tree. Returns once the request is made; the operation reaches
    /// <see cref="ExecutionState.Cancelled"/> (and <see cref="ExecutionOperation.Completion"/>) when the tree is gone.
    /// Stopping a finished operation succeeds without effect.
    /// </summary>
    public OperationResult<Unit> Stop(string id)
    {
        var found = Find(id);
        if (!found.IsSuccess)
        {
            return OperationResult<Unit>.Failure(found.Error);
        }

        found.Value.Cancel();
        return OperationResult.Success();
    }

    /// <summary>The operation with this id, or <c>not_found</c>. Ids are never reused.</summary>
    public OperationResult<ExecutionOperation> Find(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (_gate)
        {
            return _operations.Find(o => o.Id == id) is { } operation
                ? OperationResult.Success(operation)
                : OperationResult<ExecutionOperation>.Failure(ErrorCodes.NotFound, $"No operation has the id '{id}'.");
        }
    }

    /// <summary>Retained operations in start order: every running one, plus the newest finished ones.</summary>
    public IReadOnlyList<ExecutionOperation> List()
    {
        lock (_gate)
        {
            return [.. _operations];
        }
    }

    /// <summary>
    /// Terminates every running operation's process tree and waits (bounded) for them to finish. Later starts fail
    /// with <c>invalid_state</c>.
    /// </summary>
    public void Dispose()
    {
        ExecutionOperation[] running;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            running = [.. _operations.Where(o => o.IsRunning)];
        }

        foreach (var operation in running)
        {
            operation.Cancel();
        }

        Task.WaitAll([.. running.Select(o => o.Completion)], DisposeWait);
    }

    /// <summary>The process to run for a command, with its working directory checked now (links are re-resolved per start).</summary>
    private OperationResult<ProcessSpec> ResolveProcess(ExecutionCommand command)
    {
        // Re-resolved at every start: a link may have been retargeted since the command was declared.
        var directory = _root.Resolve(command.WorkingDirectory ?? ".");
        if (!directory.IsSuccess)
        {
            return OperationResult<ProcessSpec>.Failure(directory.Error);
        }

        var path = directory.Value.Absolute.Value;
        if (!Directory.Exists(path))
        {
            return OperationResult<ProcessSpec>.Failure(ErrorCodes.NotFound, $"Working directory '{command.WorkingDirectory}' is not a directory.");
        }

        var environment = command.Environment.Count == 0 ? null : command.Environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
        return OperationResult.Success(new ProcessSpec(command.Executable, command.Arguments, path, environment));
    }

    private OperationResult<ExecutionOperation> Launch(ExecutionCommand command)
    {
        if (command.Console == ExecutionConsole.IntegratedTerminal)
        {
            return OperationResult<ExecutionOperation>.Failure(
                ErrorCodes.InvalidArgument, $"Command '{command.Id}' runs in the integrated terminal; use StartInTerminal.");
        }

        var resolved = ResolveProcess(command);
        if (!resolved.IsSuccess)
        {
            return OperationResult<ExecutionOperation>.Failure(resolved.Error);
        }

        var spec = resolved.Value;
        ExecutionOperation operation;
        lock (_gate)
        {
            if (_disposed)
            {
                return OperationResult<ExecutionOperation>.Failure(ErrorCodes.InvalidState, "The execution service is shut down.");
            }

            if (_operations.Count(o => o.IsRunning) >= MaxRunningOperations)
            {
                return OperationResult<ExecutionOperation>.Failure(
                    ErrorCodes.LimitExceeded, $"At most {MaxRunningOperations} operations can run at once; stop one first.");
            }

            operation = new ExecutionOperation("exec-" + (++_lastId).ToString(System.Globalization.CultureInfo.InvariantCulture), command.Id, MaxOutputBytes);
            _operations.Add(operation);
        }

        RaiseStarted(operation);
        _ = RunAsync(operation, spec);
        return OperationResult.Success(operation);
    }

    private void RaiseStarted(ExecutionOperation operation)
    {
        var handlers = Started;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<Action<ExecutionOperation>>())
        {
            try
            {
                handler(operation);
            }
            catch (Exception)
            {
                // A subscriber's failure is its own; the operation has started and must not be reported as failed.
            }
        }
    }

    /// <summary>Runs one operation to its final state. Never throws: every outcome, including a fault, becomes the operation's state.</summary>
    private async Task RunAsync(ExecutionOperation operation, ProcessSpec spec)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(spec, operation.Append, cancellationToken: operation.Token).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                operation.Finish(ExecutionState.Failed, null, result.Error);
            }
            else if (result.Value.Cancelled)
            {
                operation.Finish(ExecutionState.Cancelled, null, null);
            }
            else
            {
                operation.Finish(result.Value.ExitCode == 0 ? ExecutionState.Succeeded : ExecutionState.Failed, result.Value.ExitCode, null);
            }
        }
        catch (Exception exception)
        {
            operation.Finish(ExecutionState.Failed, null, OperationError.FromException(exception));
        }

        Retire();
        operation.Complete();
    }

    /// <summary>Drops the oldest finished operations beyond <see cref="MaxRetainedOperations"/>; running ones are never dropped.</summary>
    private void Retire()
    {
        lock (_gate)
        {
            var finished = _operations.Count(o => !o.IsRunning);
            for (var i = 0; finished > MaxRetainedOperations && i < _operations.Count; i++)
            {
                if (!_operations[i].IsRunning)
                {
                    _operations.RemoveAt(i--);
                    finished--;
                }
            }
        }
    }

    private static ExecutionCommand Command(string id, ExecutionCommandKind kind, string executable, string? workingDirectory, params string[] arguments) =>
        new()
        {
            Id = id,
            Kind = kind,
            Executable = executable,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
        };

    private static OperationResult<ExecutionOperation> Untrusted() =>
        OperationResult<ExecutionOperation>.Failure(ErrorCodes.PermissionDenied, "This workspace is not trusted for running commands; nothing was started.");
}
