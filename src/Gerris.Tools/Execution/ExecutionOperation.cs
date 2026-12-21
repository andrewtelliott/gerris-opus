using Gerris.Core.Output;
using Gerris.Core.Results;
using Gerris.Platform.Processes;

namespace Gerris.Tools.Execution;

/// <summary>Lifecycle of one started command. <see cref="Running"/> is the only state that is not final.</summary>
public enum ExecutionState
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>
/// An operation read at one point in time. <see cref="ExitCode"/> is set only when the process ran to its own exit;
/// a launch failure sets <see cref="Error"/> instead.
/// </summary>
public sealed record ExecutionSnapshot(
    string Id,
    string CommandId,
    ExecutionState State,
    int? ExitCode,
    OperationError? Error,
    OutputSnapshot Output);

/// <summary>
/// One started command. Output is retained in a <see cref="BoundedOutputBuffer"/>, so a noisy process cannot grow
/// memory without limit. Thread-safe; <see cref="Changed"/> is raised on output and state changes from whichever
/// thread produced them.
/// </summary>
public sealed class ExecutionOperation
{
    private readonly BoundedOutputBuffer _output;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private ExecutionState _state = ExecutionState.Running;
    private int? _exitCode;
    private OperationError? _error;

    internal ExecutionOperation(string id, string commandId, int maxOutputBytes)
    {
        Id = id;
        CommandId = commandId;
        _output = new BoundedOutputBuffer(maxOutputBytes);
    }

    public string Id { get; }

    /// <summary>The declared command this operation runs.</summary>
    public string CommandId { get; }

    /// <summary>Completes once the operation reached a final state and its process tree is gone.</summary>
    public Task Completion => _completion.Task;

    public event Action? Changed;

    /// <summary>True until <see cref="Finish"/> records a final state.</summary>
    internal bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _state == ExecutionState.Running;
            }
        }
    }

    public ExecutionSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new ExecutionSnapshot(Id, CommandId, _state, _exitCode, _error, _output.Snapshot());
        }
    }

    internal CancellationToken Token => _cancellation.Token;

    /// <summary>Requests termination of the process tree. Has no effect once the operation has finished.</summary>
    internal void Cancel() => _cancellation.Cancel();

    internal void Append(OutputChunk chunk)
    {
        _output.Append(chunk.Stream == OutputStream.Stdout ? "stdout" : "stderr", chunk.Text);
        Changed?.Invoke();
    }

    internal void Finish(ExecutionState state, int? exitCode, OperationError? error)
    {
        lock (_gate)
        {
            _state = state;
            _exitCode = exitCode;
            _error = error;
        }

        Changed?.Invoke();
    }

    /// <summary>Signals <see cref="Completion"/>; called once the owner has finished its bookkeeping for this operation.</summary>
    internal void Complete() => _completion.TrySetResult();
}
