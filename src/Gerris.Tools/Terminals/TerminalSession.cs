using System.Buffers;
using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Terminals;

namespace Gerris.Tools.Terminals;

public enum TerminalState
{
    /// <summary>The shell is running and accepts input.</summary>
    Running,

    /// <summary>The shell exited by itself; its output stays readable until the session is closed.</summary>
    Exited,

    /// <summary>The session was closed: the shell's process tree is gone and the terminal is released.</summary>
    Closed,
}

/// <summary>Caps applied to every terminal session.</summary>
public sealed record TerminalLimits(
    int ScrollbackBytes = 1024 * 1024,
    int ScrollbackLines = 10_000,
    int MaxInputBytes = 1024 * 1024,
    int ScreenHistoryRows = 1000)
{
    public static TerminalLimits Default { get; } = new();
}

/// <summary>
/// One terminal: a shell behind a pseudo-terminal, its size and its bounded output history. Shared by the desktop
/// panel, MCP and headless. Output is pumped on a dedicated thread, so nothing here blocks on the shell except
/// <see cref="Write(ReadOnlySpan{byte})"/> when the shell stops reading.
/// </summary>
public sealed class TerminalSession
{
    /// <summary>Default page size for output reads.</summary>
    public const int DefaultPageLines = 1000;

    /// <summary>Default byte budget for output reads.</summary>
    public const int DefaultPageBytes = 64 * 1024;

    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    private readonly IPseudoTerminal _terminal;
    private readonly TerminalLimits _limits;
    private readonly Thread _pump;
    private readonly Lock _sizeGate = new();
    private readonly Lock _replyGate = new();
    private readonly Lock _signalGate = new();
    private readonly string _initialTitle;
    private TaskCompletionSource _outputSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _outputEnded;
    private Task _replies = Task.CompletedTask;
    private TerminalSize _size;
    private int _closed;

    internal TerminalSession(string id, string title, IPseudoTerminal terminal, TerminalSize size, TerminalLimits limits)
    {
        Id = id;
        _initialTitle = title;
        _terminal = terminal;
        _size = size;
        _limits = limits;
        Scrollback = new TerminalScrollback(limits.ScrollbackBytes, limits.ScrollbackLines);
        Screen = new TerminalScreen(size, limits.ScreenHistoryRows) { Reply = QueueReply };
        _pump = new Thread(PumpOutput) { IsBackground = true, Name = "gerris-terminal-" + id };
        _pump.Start();
        _ = terminal.Exited.ContinueWith(static (_, state) => ((TerminalSession)state!).RaiseChanged(), this, TaskScheduler.Default);
    }

    public string Id { get; }

    /// <summary>The title the running program set (OSC 0/2), else the name the session was created with.</summary>
    public string Title => Screen.Title is { Length: > 0 } programTitle ? programTitle : _initialTitle;

    /// <summary>The rendered terminal: grid, colors, cursor and bounded history (what a panel draws).</summary>
    public TerminalScreen Screen { get; }

    public int ProcessId => _terminal.ProcessId;

    public TerminalSize Size
    {
        get
        {
            lock (_sizeGate)
            {
                return _size;
            }
        }
    }

    public TerminalState State =>
        Volatile.Read(ref _closed) != 0 ? TerminalState.Closed
        : _terminal.Exited.IsCompleted ? TerminalState.Exited
        : TerminalState.Running;

    /// <summary>The shell's exit code once it has exited or been terminated by <see cref="Close"/>.</summary>
    public int? ExitCode => _terminal.Exited.IsCompletedSuccessfully ? _terminal.Exited.Result : null;

    /// <summary>True once no more output can arrive: the terminal reported its end, or the session was closed.</summary>
    public bool OutputEnded => _outputEnded;

    internal TerminalScrollback Scrollback { get; }

    /// <summary>
    /// Raised after output arrived, the shell exited, the size changed or the session closed. Runs on the output
    /// pump or a pool thread, never on the caller's: UI subscribers marshal to their own thread.
    /// </summary>
    public event Action<TerminalSession>? Changed;

    /// <summary>Sends <paramref name="text"/> to the shell as UTF-8, exactly as given (no newline is added).</summary>
    public OperationResult<Unit> Write(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > _limits.MaxInputBytes)
        {
            return InputTooLarge(Encoding.UTF8.GetByteCount(text));
        }

        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(text.Length));
        try
        {
            return Write(buffer.AsSpan(0, Encoding.UTF8.GetBytes(text, buffer)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Sends raw input to the shell. <c>invalid_state</c> (detail <c>reason</c> = <c>closed</c> or <c>exited</c>)
    /// when the session no longer accepts input; <c>limit_exceeded</c> above the per-call input cap.
    /// </summary>
    public OperationResult<Unit> Write(ReadOnlySpan<byte> input)
    {
        if (State is var state and not TerminalState.Running)
        {
            return NotRunning(state);
        }

        if (input.Length > _limits.MaxInputBytes)
        {
            return InputTooLarge(input.Length);
        }

        return input.IsEmpty ? OperationResult.Success() : _terminal.Write(input);
    }

    /// <summary>
    /// Interrupts the program in the foreground, as Ctrl+C does: sends the ETX byte, which the terminal's line discipline
    /// turns into SIGINT for the terminal's foreground process group. The shell that owns the terminal survives unless it is
    /// itself in the foreground; a program that turned signal keys off receives the byte as input, as in any terminal.
    /// Same failures as <see cref="Write(ReadOnlySpan{byte})"/>.
    /// </summary>
    public OperationResult<Unit> Interrupt()
    {
        ReadOnlySpan<byte> etx = [0x03];
        return Write(etx);
    }

    /// <summary>
    /// Output lines with sequence &gt; <paramref name="afterSequence"/> (0 reads from the oldest retained line), at
    /// most <paramref name="maxLines"/> lines and <paramref name="maxBytes"/> UTF-8 bytes (one line is always
    /// returned if any exists). Continue with the page's <c>NextCursor</c>; <c>MissedLines</c> and <c>Truncated</c>
    /// say when the scrollback cap dropped output this reader had not seen. Works in every session state.
    /// <c>invalid_argument</c> for a cursor outside <c>[0, Latest]</c> or a limit below 1.
    /// </summary>
    public OperationResult<TerminalOutputPage> ReadOutput(long afterSequence = 0, int maxLines = DefaultPageLines, int maxBytes = DefaultPageBytes) =>
        Scrollback.Read(afterSequence, maxLines, maxBytes);

    /// <summary>
    /// Like <see cref="ReadOutput"/>, but when no completed line follows the cursor and the terminal has produced
    /// nothing since the caller's last page (<paramref name="afterTotalBytes"/> = that page's <c>TotalBytes</c>;
    /// 0 for a first read), waits until output arrives, the output ends, or <paramref name="timeout"/> elapses
    /// (then returns the unchanged page).
    /// <c>cancelled</c> when <paramref name="cancellationToken"/> fires first.
    /// </summary>
    public async ValueTask<OperationResult<TerminalOutputPage>> WaitOutputAsync(
        long afterSequence,
        long afterTotalBytes,
        TimeSpan timeout,
        int maxLines = DefaultPageLines,
        int maxBytes = DefaultPageBytes,
        CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero || timeout > MaxWait)
        {
            return OperationResult<TerminalOutputPage>.Failure(
                ErrorCodes.InvalidArgument, $"The wait must be between 0 and {MaxWait.TotalMinutes:0} minutes.");
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(timeout);
        while (true)
        {
            // Taken before reading, so output arriving after the read still completes this signal.
            Task signal;
            lock (_signalGate)
            {
                signal = _outputSignal.Task;
            }

            var ended = _outputEnded;
            var page = Scrollback.Read(afterSequence, maxLines, maxBytes);
            // Something to hand over: completed lines past the cursor, or any output newer than the caller's page.
            if (!page.IsSuccess || page.Value.NextCursor > afterSequence || page.Value.TotalBytes > afterTotalBytes || ended)
            {
                return page;
            }

            try
            {
                await signal.WaitAsync(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return cancellationToken.IsCancellationRequested
                    ? OperationResult<TerminalOutputPage>.Failure(ErrorCodes.Cancelled, "Waiting for terminal output was cancelled.")
                    : page;
            }
        }
    }

    /// <summary>
    /// Resizes the terminal. After the shell has exited only the recorded size changes; a closed session rejects it.
    /// </summary>
    public OperationResult<Unit> Resize(TerminalSize size)
    {
        if (!size.IsValid)
        {
            return OperationResult<Unit>.Failure(
                ErrorCodes.InvalidArgument, $"Terminal size {size} is outside 1..{TerminalSize.MaxDimension} columns and rows.");
        }

        lock (_sizeGate)
        {
            var state = State;
            if (state == TerminalState.Closed)
            {
                return NotRunning(state);
            }

            if (size == _size)
            {
                return OperationResult.Success();
            }

            if (state == TerminalState.Running && _terminal.Resize(size) is { IsSuccess: false } failed && State == TerminalState.Running)
            {
                return failed;
            }

            _size = size;
            Screen.Resize(size);
        }

        RaiseChanged();
        return OperationResult.Success();
    }

    /// <summary>
    /// Ends the session: terminates the shell and every descendant still in its process tree, releases the
    /// terminal and stops the output pump. Safe to call repeatedly and after the shell has exited.
    /// </summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _terminal.Dispose();
        if (Thread.CurrentThread != _pump)
        {
            _pump.Join();
        }

        RaiseChanged();
    }

    private void PumpOutput()
    {
        var bytes = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var decoder = Encoding.UTF8.GetDecoder();
        while (_terminal.Read(bytes) is > 0 and var read)
        {
            // The decoder carries a multi-byte character split across two reads.
            var decoded = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
            Scrollback.Append(chars.AsSpan(0, decoded));
            Screen.Write(bytes.AsSpan(0, read));
            SignalOutput();
            RaiseChanged();
        }

        _outputEnded = true;
        SignalOutput();
        RaiseChanged();
    }

    private void SignalOutput()
    {
        TaskCompletionSource signal;
        lock (_signalGate)
        {
            signal = _outputSignal;
            _outputSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        signal.SetResult();
    }

    private OperationResult<Unit> NotRunning(TerminalState state) => OperationResult<Unit>.Failure(
        ErrorCodes.InvalidState,
        $"Terminal '{Id}' is {(state == TerminalState.Closed ? "closed" : "no longer running: its shell exited")}.",
        new Dictionary<string, string> { ["reason"] = state == TerminalState.Closed ? "closed" : "exited" });

    private OperationResult<Unit> InputTooLarge(int bytes) => OperationResult<Unit>.Failure(
        ErrorCodes.LimitExceeded, $"Terminal input of {bytes} bytes exceeds the {_limits.MaxInputBytes}-byte limit per write.");

    /// <summary>
    /// Sends an emulator reply (cursor position report, …) to the shell in order, off the output pump: a pump
    /// blocked on a full input queue while the shell is blocked on its output would deadlock both.
    /// </summary>
    private void QueueReply(string reply)
    {
        var bytes = Encoding.UTF8.GetBytes(reply);
        lock (_replyGate)
        {
            _replies = _replies.ContinueWith(
                static (previous, state) =>
                {
                    var (terminal, input) = ((IPseudoTerminal, byte[]))state!;
                    _ = terminal.Write(input);
                },
                (_terminal, bytes),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    private void RaiseChanged() => Changed?.Invoke(this);
}
