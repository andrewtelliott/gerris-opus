using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Gerris.Core.Results;
using Gerris.Platform.Processes;

namespace Gerris.Platform.Terminals;

/// <summary>
/// macOS pseudo-terminal. The child is started with <c>posix_spawn</c> (never <c>fork</c> inside the managed
/// runtime) as the leader of a new session; opening the terminal device as its standard input makes that device
/// its controlling terminal, so job control and Ctrl+C work. The parent's descriptors are close-on-exec and the
/// spawn closes everything else by default, so nothing leaks into the shell.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed unsafe partial class MacPseudoTerminal : IPseudoTerminal
{
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _readGate = new();
    private readonly Lock _writeGate = new();
    private readonly Lock _sizeGate = new();
    private readonly Lock _processGate = new();
    private readonly int _master;
    private readonly int _wakeRead;
    private readonly int _wakeWrite;
    private bool _reaped;
    private int _disposed;

    private MacPseudoTerminal(int processId, int master, int wakeRead, int wakeWrite)
    {
        ProcessId = processId;
        _master = master;
        _wakeRead = wakeRead;
        _wakeWrite = wakeWrite;
        new Thread(WaitForExit, maxStackSize: 256 * 1024) { IsBackground = true, Name = "gerris-pty-exit-" + processId }.Start();
    }

    public int ProcessId { get; }

    public Task<int> Exited => _exited.Task;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public static OperationResult<IPseudoTerminal> Start(string executable, ProcessSpec spec, TerminalSize size)
    {
        var window = new WinSize { Rows = (ushort)size.Rows, Columns = (ushort)size.Columns };
        var slaveName = stackalloc byte[128];
        if (openpty(out var master, out var slave, slaveName, 0, ref window) != 0)
        {
            return Failed("openpty", Marshal.GetLastPInvokeError());
        }

        Span<int> wake = [-1, -1];
        var actions = (nint)0;
        var attributes = (nint)0;
        var strings = new List<nint>();
        try
        {
            fixed (int* wakePointer = wake)
            {
                if (pipe(wakePointer) != 0)
                {
                    return Failed("pipe", Marshal.GetLastPInvokeError());
                }
            }

            // Close-on-exec keeps these out of every other child the process starts; the master is non-blocking so
            // reads and writes can be abandoned on dispose.
            if (Fcntl(master, F_SETFD, FD_CLOEXEC) != 0 || Fcntl(slave, F_SETFD, FD_CLOEXEC) != 0
                || Fcntl(wake[0], F_SETFD, FD_CLOEXEC) != 0 || Fcntl(wake[1], F_SETFD, FD_CLOEXEC) != 0
                || Fcntl(master, F_SETFL, Fcntl(master, F_GETFL, 0) | O_NONBLOCK) != 0)
            {
                return Failed("fcntl", Marshal.GetLastPInvokeError());
            }

            // Order matters: the new session exists before the file actions run, so opening the terminal device as
            // descriptor 0 makes it the child's controlling terminal.
            var error = posix_spawn_file_actions_init(out actions);
            error = error != 0 ? error : posix_spawn_file_actions_addopen(ref actions, 0, slaveName, O_RDWR, 0);
            error = error != 0 ? error : posix_spawn_file_actions_adddup2(ref actions, 0, 1);
            error = error != 0 ? error : posix_spawn_file_actions_adddup2(ref actions, 0, 2);
            if (error == 0 && spec.WorkingDirectory is not null)
            {
                error = posix_spawn_file_actions_addchdir_np(ref actions, NativeString(spec.WorkingDirectory, strings));
            }

            // The runtime ignores or blocks some signals (SIGPIPE, …); the shell must start with defaults.
            var allSignals = uint.MaxValue;
            var noSignals = 0u;
            error = error != 0 ? error : posix_spawnattr_init(out attributes);
            error = error != 0 ? error : posix_spawnattr_setsigdefault(ref attributes, ref allSignals);
            error = error != 0 ? error : posix_spawnattr_setsigmask(ref attributes, ref noSignals);
            error = error != 0 ? error : posix_spawnattr_setflags(
                ref attributes, POSIX_SPAWN_SETSID | POSIX_SPAWN_CLOEXEC_DEFAULT | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK);
            if (error != 0)
            {
                return Failed("posix_spawn setup", error);
            }

            var environment = PseudoTerminal.MergedEnvironment(spec, StringComparer.Ordinal);
            var argv = NativeArray([executable, .. spec.Arguments], strings);
            var envp = NativeArray([.. environment.Select(variable => variable.Key + "=" + variable.Value)], strings);
            error = posix_spawn(out var processId, NativeString(executable, strings), ref actions, ref attributes, argv, envp);
            if (error != 0)
            {
                return OperationResult<IPseudoTerminal>.Failure(
                    error is EACCES or EPERM ? ErrorCodes.PermissionDenied : error == ENOENT ? ErrorCodes.NotFound : ErrorCodes.Internal,
                    $"'{executable}' could not be started in a terminal: {Marshal.GetPInvokeErrorMessage(error)}");
            }

            var terminal = new MacPseudoTerminal(processId, master, wake[0], wake[1]);
            master = wake[0] = wake[1] = -1;
            return OperationResult.Success<IPseudoTerminal>(terminal);
        }
        finally
        {
            if (actions != 0)
            {
                _ = posix_spawn_file_actions_destroy(ref actions);
            }

            if (attributes != 0)
            {
                _ = posix_spawnattr_destroy(ref attributes);
            }

            foreach (var pointer in strings)
            {
                NativeMemory.Free((void*)pointer);
            }

            Close(slave);
            Close(master);
            Close(wake[0]);
            Close(wake[1]);
        }
    }

    public int Read(Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfZero(buffer.Length);
        lock (_readGate)
        {
            fixed (byte* target = buffer)
            {
                while (!IsDisposed && WaitFor(POLLIN))
                {
                    var count = read(_master, target, (nuint)buffer.Length);
                    if (count > 0)
                    {
                        return (int)count;
                    }

                    // 0 (or EIO) means every process holding the terminal has gone.
                    if (count == 0 || Marshal.GetLastPInvokeError() is not (EINTR or EAGAIN))
                    {
                        break;
                    }
                }
            }

            return 0;
        }
    }

    public OperationResult<Unit> Write(ReadOnlySpan<byte> input)
    {
        lock (_writeGate)
        {
            fixed (byte* source = input)
            {
                var sent = 0;
                while (sent < input.Length)
                {
                    if (IsDisposed)
                    {
                        return Gone();
                    }

                    var count = write(_master, source + sent, (nuint)(input.Length - sent));
                    if (count > 0)
                    {
                        sent += (int)count;
                        continue;
                    }

                    // EAGAIN: the terminal's input queue is full until the child reads.
                    var error = Marshal.GetLastPInvokeError();
                    if (error != EINTR && (error != EAGAIN || !WaitFor(POLLOUT)))
                    {
                        return Gone();
                    }
                }
            }

            return OperationResult.Success();
        }
    }

    public OperationResult<Unit> Resize(TerminalSize size)
    {
        if (!size.IsValid)
        {
            return OperationResult<Unit>.Failure(
                ErrorCodes.InvalidArgument, $"Terminal size {size} is outside 1..{TerminalSize.MaxDimension} columns and rows.");
        }

        lock (_sizeGate)
        {
            // The kernel delivers SIGWINCH to the terminal's foreground process group.
            var window = new WinSize { Rows = (ushort)size.Rows, Columns = (ushort)size.Columns };
            return !IsDisposed && Ioctl(_master, TIOCSWINSZ, (nint)(&window)) == 0 ? OperationResult.Success() : Gone();
        }
    }

    /// <summary>
    /// Kills the shell and every descendant still in its process tree, reaps it, and closes the terminal (the
    /// kernel then hangs up anything left in its session). Releases blocked readers and writers. Repeatable.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var signal = (byte)1;
        _ = write(_wakeWrite, &signal, 1);

        lock (_processGate)
        {
            // Unreaped means the process id still names our child (possibly as a zombie): it cannot have been reused.
            if (!_reaped)
            {
                try
                {
                    using var shell = Process.GetProcessById(ProcessId);
                    shell.Kill(entireProcessTree: true);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception)
                {
                    // Already gone, or a descendant refused the signal; the shell itself is killed below.
                }

                _ = kill(ProcessId, SIGKILL);
            }
        }

        // Close the master before waiting for the exit: a session leader that exits drains its controlling
        // terminal first, and with the reader released nothing else would ever take the pending output.
        lock (_readGate)
        {
            lock (_writeGate)
            {
                lock (_sizeGate)
                {
                    Close(_master);
                    Close(_wakeRead);
                    Close(_wakeWrite);
                }
            }
        }

        _exited.Task.Wait(ExitWait);
    }

    /// <summary>Blocks until the master is ready for <paramref name="events"/>; false when the terminal is being disposed.</summary>
    private bool WaitFor(short events)
    {
        var descriptors = stackalloc PollFd[2];
        while (true)
        {
            descriptors[0] = new PollFd { Descriptor = _master, Events = events };
            descriptors[1] = new PollFd { Descriptor = _wakeRead, Events = POLLIN };
            if (poll(descriptors, 2, -1) < 0)
            {
                if (Marshal.GetLastPInvokeError() == EINTR)
                {
                    continue;
                }

                return false;
            }

            return descriptors[1].Returned == 0 && !IsDisposed;
        }
    }

    private void WaitForExit()
    {
        // WNOWAIT leaves the child unreaped, so its id stays ours until the reap below happens under the lock
        // that Dispose takes before signalling it: a recycled process id can never be killed.
        var info = stackalloc byte[SigInfoSize];
        int waited;
        do
        {
            waited = waitid(P_PID, (uint)ProcessId, info, WEXITED | WNOWAIT);
        }
        while (waited != 0 && Marshal.GetLastPInvokeError() == EINTR);

        int reaped;
        var status = 0;
        lock (_processGate)
        {
            do
            {
                reaped = waitpid(ProcessId, out status, 0);
            }
            while (reaped < 0 && Marshal.GetLastPInvokeError() == EINTR);
            _reaped = true;
        }

        // Exit status, or 128 + signal like a shell reports it; -1 when something else reaped the child first.
        _exited.TrySetResult(reaped != ProcessId ? -1 : (status & 0x7F) == 0 ? (status >> 8) & 0xFF : 128 + (status & 0x7F));
    }

    private static OperationResult<Unit> Gone() =>
        OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The terminal is closed or its shell has exited.");

    private static OperationResult<IPseudoTerminal> Failed(string step, int error) =>
        OperationResult<IPseudoTerminal>.Failure(ErrorCodes.Internal, $"Creating a pseudo-terminal failed in {step}: {Marshal.GetPInvokeErrorMessage(error)}");

    private static void Close(int descriptor)
    {
        if (descriptor >= 0)
        {
            _ = close(descriptor);
        }
    }

    private static byte* NativeString(string text, List<nint> owned)
    {
        var size = System.Text.Encoding.UTF8.GetByteCount(text);
        var pointer = (byte*)NativeMemory.Alloc((nuint)size + 1);
        owned.Add((nint)pointer);
        System.Text.Encoding.UTF8.GetBytes(text, new Span<byte>(pointer, size));
        pointer[size] = 0;
        return pointer;
    }

    private static byte** NativeArray(string[] items, List<nint> owned)
    {
        var array = (byte**)NativeMemory.Alloc((nuint)(items.Length + 1), (nuint)sizeof(byte*));
        owned.Add((nint)array);
        for (var i = 0; i < items.Length; i++)
        {
            array[i] = NativeString(items[i], owned);
        }

        array[items.Length] = null;
        return array;
    }

    // fcntl and ioctl are variadic. Apple's arm64 ABI passes variadic arguments on the stack, so on arm64 six
    // ignored register arguments push the real one there; x64 passes it in the next register as usual.
    private static int Fcntl(int descriptor, int command, int argument) =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? fcntl_arm64(descriptor, command, 0, 0, 0, 0, 0, 0, argument)
            : fcntl_x64(descriptor, command, argument);

    private static int Ioctl(int descriptor, nuint request, nint argument) =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? ioctl_arm64(descriptor, request, 0, 0, 0, 0, 0, 0, argument)
            : ioctl_x64(descriptor, request, argument);

#pragma warning disable SA1300, IDE1006 // Native names and constants keep their C spelling.
    private const int F_SETFD = 2;
    private const int F_GETFL = 3;
    private const int F_SETFL = 4;
    private const int FD_CLOEXEC = 1;
    private const int O_RDWR = 0x2;
    private const int O_NONBLOCK = 0x4;
    private const nuint TIOCSWINSZ = 0x80087467;
    private const short POSIX_SPAWN_SETSIGDEF = 0x0004;
    private const short POSIX_SPAWN_SETSIGMASK = 0x0008;
    private const short POSIX_SPAWN_SETSID = 0x0400;
    private const short POSIX_SPAWN_CLOEXEC_DEFAULT = 0x4000;
    private const short POLLIN = 0x1;
    private const short POLLOUT = 0x4;
    private const int P_PID = 1;
    private const int WEXITED = 0x4;
    private const int WNOWAIT = 0x20;
    private const int SigInfoSize = 104;
    private const int SIGKILL = 9;
    private const int EPERM = 1;
    private const int ENOENT = 2;
    private const int EINTR = 4;
    private const int EACCES = 13;
    private const int EAGAIN = 35;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort Rows;
        public ushort Columns;
        public ushort WidthPixels;
        public ushort HeightPixels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Descriptor;
        public short Events;
        public short Returned;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int openpty(out int master, out int slave, byte* name, nint termios, ref WinSize size);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int pipe(int* descriptors);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int fcntl_arm64(int descriptor, int command, nint r2, nint r3, nint r4, nint r5, nint r6, nint r7, nint argument);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int fcntl_x64(int descriptor, int command, nint argument);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int ioctl_arm64(int descriptor, nuint request, nint r2, nint r3, nint r4, nint r5, nint r6, nint r7, nint argument);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int ioctl_x64(int descriptor, nuint request, nint argument);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint read(int descriptor, byte* buffer, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint write(int descriptor, byte* buffer, nuint count);

    [LibraryImport("libc")]
    private static partial int close(int descriptor);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(PollFd* descriptors, uint count, int timeoutMilliseconds);

    [LibraryImport("libc")]
    private static partial int kill(int processId, int signal);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int waitpid(int processId, out int status, int options);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int waitid(int idType, uint id, byte* info, int options);

    // The posix_spawn family returns the error number instead of setting errno.
    [LibraryImport("libc")]
    private static partial int posix_spawn(out int processId, byte* path, ref nint actions, ref nint attributes, byte** argv, byte** envp);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_init(out nint actions);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_destroy(ref nint actions);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_addopen(ref nint actions, int descriptor, byte* path, int flags, ushort mode);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_adddup2(ref nint actions, int descriptor, int newDescriptor);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_addchdir_np(ref nint actions, byte* path);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_init(out nint attributes);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_destroy(ref nint attributes);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setflags(ref nint attributes, short flags);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setsigdefault(ref nint attributes, ref uint signals);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setsigmask(ref nint attributes, ref uint signals);
#pragma warning restore SA1300, IDE1006
}
