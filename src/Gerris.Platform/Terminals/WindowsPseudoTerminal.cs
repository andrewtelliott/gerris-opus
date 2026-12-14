using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Microsoft.Win32.SafeHandles;

namespace Gerris.Platform.Terminals;

/// <summary>The two strings <c>CreateProcessW</c> needs, built from argument arrays (pure; testable on any OS).</summary>
internal static class WindowsCommandLine
{
    /// <summary>Quotes each argument so the C runtime's parser (<c>CommandLineToArgvW</c> rules) returns it verbatim.</summary>
    public static string Build(string executable, IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder();
        Append(line, executable);
        foreach (var argument in arguments)
        {
            line.Append(' ');
            Append(line, argument);
        }

        return line.ToString();
    }

    /// <summary>A Unicode environment block: <c>name=value\0</c> sorted by name, ended by an extra <c>\0</c>.</summary>
    public static string EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(variable => variable.Key, StringComparer.OrdinalIgnoreCase))
        {
            block.Append(name).Append('=').Append(value).Append('\0');
        }

        return block.Append('\0').ToString();
    }

    private static void Append(StringBuilder line, string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            line.Append(argument);
            return;
        }

        line.Append('"');
        for (var i = 0; i < argument.Length; i++)
        {
            var backslashes = 0;
            while (i < argument.Length && argument[i] == '\\')
            {
                backslashes++;
                i++;
            }

            if (i == argument.Length)
            {
                // Backslashes before the closing quote are doubled so the quote still closes.
                line.Append('\\', backslashes * 2);
            }
            else if (argument[i] == '"')
            {
                line.Append('\\', (backslashes * 2) + 1).Append('"');
            }
            else
            {
                line.Append('\\', backslashes).Append(argument[i]);
            }
        }

        line.Append('"');
    }
}

/// <summary>
/// Windows pseudo-terminal (ConPTY): two pipes joined to a pseudoconsole, and the child attached to it through a
/// process-thread attribute list. The console host outlives the shell, so the pseudoconsole is closed when the
/// shell exits; that flushes the final output and ends the output pipe.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsPseudoTerminal : IPseudoTerminal
{
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _readGate = new();
    private readonly Lock _writeGate = new();
    private readonly Lock _consoleGate = new();
    private readonly ProcessWaitHandle _exitHandle;
    private readonly RegisteredWaitHandle _exitWait;
    private readonly nint _process;
    private nint _console;
    private nint _input;
    private nint _output;
    private int _disposed;

    private WindowsPseudoTerminal(nint console, nint input, nint output, nint process, int processId)
    {
        _console = console;
        _input = input;
        _output = output;
        _process = process;
        ProcessId = processId;
        _exitHandle = new ProcessWaitHandle(process);
        _exitWait = ThreadPool.RegisterWaitForSingleObject(
            _exitHandle, static (state, _) => ((WindowsPseudoTerminal)state!).OnExited(), this, Timeout.Infinite, executeOnlyOnce: true);
    }

    public int ProcessId { get; }

    public Task<int> Exited => _exited.Task;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public static OperationResult<IPseudoTerminal> Start(string executable, ProcessSpec spec, TerminalSize size)
    {
        nint inputRead = 0, inputWrite = 0, outputRead = 0, outputWrite = 0, console = 0, attributes = 0;
        var attributesInitialized = false;
        try
        {
            if (!CreatePipe(out inputRead, out inputWrite, 0, 0) || !CreatePipe(out outputRead, out outputWrite, 0, 0))
            {
                return Failed("CreatePipe", Marshal.GetLastPInvokeError());
            }

            var result = CreatePseudoConsole(new Coord { X = (short)size.Columns, Y = (short)size.Rows }, inputRead, outputWrite, 0, out console);
            if (result < 0)
            {
                return Failed("CreatePseudoConsole", result);
            }

            // The pseudoconsole holds its own duplicates of the ends it uses.
            Close(ref inputRead);
            Close(ref outputWrite);

            nuint attributesSize = 0;
            _ = InitializeProcThreadAttributeList(0, 1, 0, ref attributesSize);
            attributes = (nint)NativeMemory.Alloc(attributesSize);
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref attributesSize))
            {
                return Failed("InitializeProcThreadAttributeList", Marshal.GetLastPInvokeError());
            }

            attributesInitialized = true;
            if (!UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, console, (nuint)sizeof(nint), 0, 0))
            {
                return Failed("UpdateProcThreadAttribute", Marshal.GetLastPInvokeError());
            }

            // STARTF_USESTDHANDLES with null handles keeps the child off this process's (possibly redirected)
            // standard handles, so it attaches to the pseudoconsole.
            var startup = new StartupInfoEx { Size = (uint)sizeof(StartupInfoEx), Flags = STARTF_USESTDHANDLES, AttributeList = attributes };
            var commandLine = (WindowsCommandLine.Build(executable, spec.Arguments) + '\0').ToCharArray();
            var environment = WindowsCommandLine.EnvironmentBlock(PseudoTerminal.MergedEnvironment(spec, StringComparer.OrdinalIgnoreCase));
            bool created;
            ProcessInformation information;
            fixed (char* application = executable)
            fixed (char* command = commandLine)
            fixed (char* block = environment)
            fixed (char* directory = spec.WorkingDirectory)
            {
                created = CreateProcessW(
                    application, command, 0, 0, false, EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, block, directory, &startup, out information);
            }

            if (!created)
            {
                var error = Marshal.GetLastPInvokeError();
                return OperationResult<IPseudoTerminal>.Failure(
                    error is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND ? ErrorCodes.NotFound
                    : error == ERROR_ACCESS_DENIED ? ErrorCodes.PermissionDenied
                    : ErrorCodes.Internal,
                    $"'{executable}' could not be started in a terminal: {Marshal.GetPInvokeErrorMessage(error)}");
            }

            _ = CloseHandle(information.Thread);
            var terminal = new WindowsPseudoTerminal(console, inputWrite, outputRead, information.Process, (int)information.ProcessId);
            console = inputWrite = outputRead = 0;
            return OperationResult.Success<IPseudoTerminal>(terminal);
        }
        finally
        {
            if (attributesInitialized)
            {
                DeleteProcThreadAttributeList(attributes);
            }

            NativeMemory.Free((void*)attributes);
            Close(ref inputRead);
            Close(ref outputWrite);
            Close(ref outputRead);
            if (console != 0)
            {
                ClosePseudoConsole(console);
            }

            Close(ref inputWrite);
        }
    }

    public int Read(Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfZero(buffer.Length);
        lock (_readGate)
        {
            fixed (byte* target = buffer)
            {
                // Fails with ERROR_BROKEN_PIPE once the pseudoconsole is closed, or ERROR_OPERATION_ABORTED on dispose.
                while (!IsDisposed && ReadFile(_output, target, (uint)buffer.Length, out var read, 0))
                {
                    if (read > 0)
                    {
                        return (int)read;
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
                    if (IsDisposed || _exited.Task.IsCompleted || !WriteFile(_input, source + sent, (uint)(input.Length - sent), out var written, 0))
                    {
                        return Gone();
                    }

                    sent += (int)written;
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

        lock (_consoleGate)
        {
            return _console != 0 && ResizePseudoConsole(_console, new Coord { X = (short)size.Columns, Y = (short)size.Rows }) >= 0
                ? OperationResult.Success()
                : Gone();
        }
    }

    /// <summary>
    /// Kills the shell and every descendant still in its process tree, closes the pseudoconsole and releases every
    /// handle. Releases blocked readers and writers. Repeatable.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!_exited.Task.IsCompleted)
        {
            // The open process handle keeps the process id from being reused.
            try
            {
                using var shell = Process.GetProcessById(ProcessId);
                shell.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception)
            {
                // Already gone, or a descendant refused; the shell itself is terminated below.
            }

            _ = TerminateProcess(_process, 1);
        }

        // Close our read end before the pseudoconsole: its host can then never block on a full output pipe
        // (ClosePseudoConsole waits for the host on Windows versions before 11 24H2).
        _ = CancelIoEx(_output, 0);
        lock (_readGate)
        {
            Close(ref _output);
        }

        CloseConsole();
        _ = CancelIoEx(_input, 0);
        lock (_writeGate)
        {
            Close(ref _input);
        }

        _exited.Task.Wait(ExitWait);
        using (var callbacksDone = new ManualResetEvent(false))
        {
            if (_exitWait.Unregister(callbacksDone))
            {
                callbacksDone.WaitOne();
            }
        }

        _exitHandle.Dispose();
        _ = CloseHandle(_process);
    }

    private void OnExited()
    {
        _exited.TrySetResult(GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : -1);
        CloseConsole();
    }

    private void CloseConsole()
    {
        lock (_consoleGate)
        {
            if (_console != 0)
            {
                ClosePseudoConsole(_console);
                _console = 0;
            }
        }
    }

    private static OperationResult<Unit> Gone() =>
        OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The terminal is closed or its shell has exited.");

    private static OperationResult<IPseudoTerminal> Failed(string step, int error) =>
        OperationResult<IPseudoTerminal>.Failure(ErrorCodes.Internal, $"Creating a pseudoconsole failed in {step}: {Marshal.GetPInvokeErrorMessage(error)}");

    private static void Close(ref nint handle)
    {
        if (handle != 0)
        {
            _ = CloseHandle(handle);
            handle = 0;
        }
    }

    /// <summary>Lets the thread pool wait on the process handle without owning it.</summary>
    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(nint process) => SafeWaitHandle = new SafeWaitHandle(process, ownsHandle: false);
    }

#pragma warning disable SA1310, IDE1006 // Native constants keep their Win32 spelling.
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    private const nuint PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;
    private const int ERROR_ACCESS_DENIED = 5;
#pragma warning restore SA1310, IDE1006

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord
    {
        public short X;
        public short Y;
    }

    /// <summary>STARTUPINFOEXW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public uint Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2Size;
        public nint Reserved2;
        public nint StandardInput;
        public nint StandardOutput;
        public nint StandardError;
        public nint AttributeList;
    }

    /// <summary>PROCESS_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(out nint readPipe, out nint writePipe, nint attributes, uint size);

    [LibraryImport("kernel32")]
    private static partial int CreatePseudoConsole(Coord size, nint input, nint output, uint flags, out nint console);

    [LibraryImport("kernel32")]
    private static partial int ResizePseudoConsole(nint console, Coord size);

    [LibraryImport("kernel32")]
    private static partial void ClosePseudoConsole(nint console);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previousValue, nint returnSize);

    [LibraryImport("kernel32")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(
        char* applicationName,
        char* commandLine,
        nint processAttributes,
        nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        char* environment,
        char* currentDirectory,
        StartupInfoEx* startupInfo,
        out ProcessInformation processInformation);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadFile(nint file, byte* buffer, uint count, out uint read, nint overlapped);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(nint file, byte* buffer, uint count, out uint written, nint overlapped);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CancelIoEx(nint file, nint overlapped);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint exitCode);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint process, out uint exitCode);
}
