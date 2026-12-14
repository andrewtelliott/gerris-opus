using Gerris.Core.Results;

namespace Gerris.Platform.Terminals;

/// <summary>Terminal grid size in character cells.</summary>
public readonly record struct TerminalSize(int Columns, int Rows)
{
    /// <summary>Upper bound per dimension; keeps screen buffers and native size fields (16-bit) in range.</summary>
    public const int MaxDimension = 1000;

    public static TerminalSize Default => new(80, 24);

    public bool IsValid => Columns is >= 1 and <= MaxDimension && Rows is >= 1 and <= MaxDimension;

    public override string ToString() => $"{Columns}x{Rows}";
}

/// <summary>
/// A child process attached to a pseudo-terminal that Gerris owns: the OS boundary behind a terminal session
/// (macOS PTY, Windows ConPTY, or a deterministic fake in tests). Disposing it ends the child and every descendant
/// still in its process tree and releases the terminal.
/// </summary>
public interface IPseudoTerminal : IDisposable
{
    int ProcessId { get; }

    /// <summary>
    /// Completes with the child's exit code once it has exited (128 + signal number when a signal ended it),
    /// including when <see cref="IDisposable.Dispose"/> terminated it. Never faults.
    /// </summary>
    Task<int> Exited { get; }

    /// <summary>
    /// Blocks until terminal output is available and copies it into <paramref name="buffer"/>. Returns 0 once no
    /// more output can arrive: every process holding the terminal has gone, or the terminal was disposed.
    /// One reader at a time.
    /// </summary>
    int Read(Span<byte> buffer);

    /// <summary>
    /// Sends all of <paramref name="input"/> to the child as if typed. Calls are serialized. May block while the
    /// child is not reading; disposing the terminal releases a blocked writer. Fails with <c>invalid_state</c>
    /// once the terminal is gone.
    /// </summary>
    OperationResult<Unit> Write(ReadOnlySpan<byte> input);

    /// <summary>Changes the terminal size and notifies the foreground process. <c>invalid_argument</c> for an invalid size.</summary>
    OperationResult<Unit> Resize(TerminalSize size);
}
