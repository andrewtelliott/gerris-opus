using System.Collections.Concurrent;
using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.Platform.Terminals;
using Gerris.Tools.Terminals;

namespace Gerris.Desktop.Tests;

/// <summary>An in-memory pseudo-terminal: the test emits output, reads what the UI typed, and ends the process at will.</summary>
internal sealed class FakeTerminal(int processId) : IPseudoTerminal
{
    private readonly BlockingCollection<byte[]> _output = new();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<byte> _input = [];
    private readonly List<TerminalSize> _resizes = [];
    private byte[] _pending = [];
    private int _disposed;

    public int ProcessId { get; } = processId;

    public Task<int> Exited => _exited.Task;

    /// <summary>Everything the UI has written to the terminal so far, decoded as UTF-8.</summary>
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

    public void Emit(string text) => _output.Add(Encoding.UTF8.GetBytes(text));

    /// <summary>The process ends by itself and closes its side of the terminal.</summary>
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
        if (_exited.Task.IsCompleted)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The fake terminal has ended.");
        }

        lock (_input)
        {
            _input.AddRange(input);
        }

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

/// <summary>Stands in for the platform launcher and records every terminal it starts.</summary>
internal sealed class FakeTerminalLauncher
{
    private readonly Lock _gate = new();
    private readonly List<FakeTerminal> _terminals = [];

    public IReadOnlyList<FakeTerminal> Terminals
    {
        get
        {
            lock (_gate)
            {
                return [.. _terminals];
            }
        }
    }

    public OperationResult<IPseudoTerminal> Start(ProcessSpec spec, TerminalSize size)
    {
        lock (_gate)
        {
            var terminal = new FakeTerminal(4000 + _terminals.Count);
            _terminals.Add(terminal);
            return OperationResult<IPseudoTerminal>.Success(terminal);
        }
    }
}
