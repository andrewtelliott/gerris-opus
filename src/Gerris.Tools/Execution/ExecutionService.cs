using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Platform.Processes;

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

    private OperationResult<ExecutionOperation> Launch(ExecutionCommand command)
    {
        // Re-resolved at every start: a link may have been retargeted since the command was declared.
        var directory = _root.Resolve(command.WorkingDirectory ?? ".");
        if (!directory.IsSuccess)
        {
            return OperationResult<ExecutionOperation>.Failure(directory.Error);
        }

        var path = directory.Value.Absolute.Value;
        if (!Directory.Exists(path))
        {
            return OperationResult<ExecutionOperation>.Failure(ErrorCodes.NotFound, $"Working directory '{command.WorkingDirectory}' is not a directory.");
        }

        var environment = command.Environment.Count == 0 ? null : command.Environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
        var spec = new ProcessSpec(command.Executable, command.Arguments, path, environment);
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
