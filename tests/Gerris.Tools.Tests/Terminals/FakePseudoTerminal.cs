using System.Collections.Concurrent;
using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Terminals;

namespace Gerris.Tools.Tests.Terminals;

/// <summary>Deterministic stand-in for the OS pseudo-terminal: tests script its output and exit and inspect what it received.</summary>
internal sealed class FakePseudoTerminal(int processId = 4242) : IPseudoTerminal
{
    private readonly BlockingCollection<byte[]> _output = new();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<byte> _input = [];
    private readonly List<TerminalSize> _resizes = [];
    private byte[] _pending = [];
    private TaskCompletionSource _inputArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public int ProcessId { get; } = processId;

    public Task<int> Exited => _exited.Task;

    public bool Disposed => Volatile.Read(ref _disposed) != 0;

    public string Input
    {
        get
        {
            lock (_input)
            {
                return Encoding.UTF8.GetString([.. _input]);
            }
        }
    }

    public IReadOnlyList<TerminalSize> Resizes
    {
        get
        {
            lock (_resizes)
            {
                return [.. _resizes];
            }
        }
    }

    /// <summary>Waits (bounded) until everything received so far equals <paramref name="expected"/>.</summary>
    public async Task WaitForInputAsync(string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            Task arrived;
            lock (_input)
            {
                if (Encoding.UTF8.GetString([.. _input]) == expected)
                {
                    return;
                }

                arrived = _inputArrived.Task;
            }

            await arrived.WaitAsync(timeout.Token);
        }
    }

    public void Emit(string text) => Emit(Encoding.UTF8.GetBytes(text));

    public void Emit(byte[] bytes) => _output.Add(bytes);

    /// <summary>The shell process ends by itself and closes its side of the terminal.</summary>
    public void Exit(int code)
    {
        _exited.TrySetResult(code);
        _output.CompleteAdding();
    }

    public int Read(Span<byte> buffer)
    {
        if (_pending.Length == 0)
        {
            try
            {
                _pending = _output.Take();
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
        }

        var count = Math.Min(buffer.Length, _pending.Length);
        _pending.AsSpan(0, count).CopyTo(buffer);
        _pending = _pending[count..];
        return count;
    }

    public OperationResult<Unit> Write(ReadOnlySpan<byte> input)
    {
        if (Disposed || _exited.Task.IsCompleted)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The fake terminal is gone.");
        }

        TaskCompletionSource arrived;
        lock (_input)
        {
            _input.AddRange(input);
            arrived = _inputArrived;
            _inputArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        arrived.SetResult();
        return OperationResult.Success();
    }

    public OperationResult<Unit> Resize(TerminalSize size)
    {
        lock (_resizes)
        {
            _resizes.Add(size);
        }

        return OperationResult.Success();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _exited.TrySetResult(137);
            _output.CompleteAdding();
        }
    }
}

internal static class TerminalWait
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>Waits (bounded) until <paramref name="condition"/> holds, re-checking on each session change signal.</summary>
    public static async Task UntilAsync(Gerris.Tools.Terminals.TerminalSession session, Func<bool> condition)
    {
        var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(Gerris.Tools.Terminals.TerminalSession _)
        {
            if (condition())
            {
                met.TrySetResult();
            }
        }

        session.Changed += Check;
        try
        {
            Check(session);
            await met.Task.WaitAsync(Limit);
        }
        finally
        {
            session.Changed -= Check;
        }
    }
}
