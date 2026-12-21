using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.Platform.Terminals;

namespace Gerris.Tools.Terminals;

/// <summary>
/// What to start in a new terminal. Everything is optional: the default is the user's shell at 80x24 in the
/// service's default directory.
/// </summary>
public sealed record TerminalStartOptions(ProcessSpec? Shell = null, TerminalSize? Size = null, string? WorkingDirectory = null, string? Title = null);

/// <summary>A listing entry: one session's identity and state at the time of the call.</summary>
public sealed record TerminalInfo(string Id, string Title, int ProcessId, TerminalSize Size, TerminalState State, int? ExitCode, bool Selected);

/// <summary>
/// The engine's terminal sessions: creation, listing and the selected session, shared by the desktop panel, MCP
/// and headless. Nothing is launched until <see cref="Create"/> is called. Sessions stay listed (output readable)
/// after their shell exits and leave the list when closed.
/// </summary>
public sealed class TerminalService : IDisposable
{
    /// <summary>Open sessions allowed at once; each costs a shell process tree, two threads and its buffers.</summary>
    public const int MaxSessions = 32;

    private readonly Func<ProcessSpec, TerminalSize, OperationResult<IPseudoTerminal>> _launcher;
    private readonly Func<string?>? _defaultWorkingDirectory;
    private readonly TerminalLimits _limits;
    private readonly Lock _gate = new();
    private readonly List<TerminalSession> _sessions = [];
    private TerminalSession? _selected;
    private int _lastId;
    private bool _disposed;

    /// <param name="launcher">The pseudo-terminal boundary; defaults to the OS adapter (<see cref="PseudoTerminal.Start"/>).</param>
    /// <param name="limits">Caps applied to every session.</param>
    /// <param name="defaultWorkingDirectory">Where a terminal starts when the caller names no directory (the open workspace root).</param>
    public TerminalService(
        Func<ProcessSpec, TerminalSize, OperationResult<IPseudoTerminal>>? launcher = null,
        TerminalLimits? limits = null,
        Func<string?>? defaultWorkingDirectory = null)
    {
        _launcher = launcher ?? PseudoTerminal.Start;
        _limits = limits ?? TerminalLimits.Default;
        _defaultWorkingDirectory = defaultWorkingDirectory;
    }

    /// <summary>Raised after a session was created or closed, or the selection changed. May run on any thread.</summary>
    public event Action? Changed;

    /// <summary>The session UI and agents act on by default: the newest one unless <see cref="Select"/> chose another.</summary>
    public TerminalSession? Selected
    {
        get
        {
            lock (_gate)
            {
                return _selected;
            }
        }
    }

    /// <summary>
    /// Starts a shell in a new pseudo-terminal. The new session becomes <see cref="Selected"/> only when
    /// <paramref name="select"/> is true; otherwise the selection stays as it was (none stays none), so an agent
    /// starting a shell never moves the user's input to it. <c>limit_exceeded</c> at
    /// <see cref="MaxSessions"/>, <c>invalid_argument</c> for an invalid size, <c>invalid_state</c> after disposal;
    /// launch failures (<c>not_found</c>, …) are passed through.
    /// </summary>
    public OperationResult<TerminalSession> Create(TerminalStartOptions? options = null, bool select = true)
    {
        options ??= new TerminalStartOptions();
        var size = options.Size ?? TerminalSize.Default;
        if (!size.IsValid)
        {
            return OperationResult<TerminalSession>.Failure(
                ErrorCodes.InvalidArgument, $"Terminal size {size} is outside 1..{TerminalSize.MaxDimension} columns and rows.");
        }

        string id;
        lock (_gate)
        {
            if (_disposed)
            {
                return Disposed();
            }

            if (_sessions.Count >= MaxSessions)
            {
                return OperationResult<TerminalSession>.Failure(
                    ErrorCodes.LimitExceeded, $"At most {MaxSessions} terminals can be open at once; close one first.");
            }

            id = "term-" + (++_lastId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var shell = options.Shell ?? PseudoTerminal.DefaultShell();
        var spec = shell with
        {
            WorkingDirectory = options.WorkingDirectory ?? shell.WorkingDirectory ?? _defaultWorkingDirectory?.Invoke(),
            Environment = TerminalEnvironment(shell.Environment),
        };
        var started = _launcher(spec, size);
        if (!started.IsSuccess)
        {
            return OperationResult<TerminalSession>.Failure(started.Error);
        }

        var session = new TerminalSession(id, options.Title ?? Path.GetFileNameWithoutExtension(spec.Executable), started.Value, size, _limits);
        bool disposed;
        lock (_gate)
        {
            disposed = _disposed;
            if (!disposed)
            {
                _sessions.Add(session);
                if (select)
                {
                    _selected = session;
                }
            }
        }

        if (disposed)
        {
            // Shut down while the shell was starting: it must not outlive the service.
            session.Close();
            return Disposed();
        }

        session.Changed += OnSessionChanged;
        OnSessionChanged(session);
        Changed?.Invoke();
        return OperationResult.Success(session);
    }

    /// <summary>Open sessions in creation order.</summary>
    public IReadOnlyList<TerminalInfo> List()
    {
        lock (_gate)
        {
            return [.. _sessions.Select(s => new TerminalInfo(s.Id, s.Title, s.ProcessId, s.Size, s.State, s.ExitCode, ReferenceEquals(s, _selected)))];
        }
    }

    /// <summary>The open session with this id, or <c>not_found</c>.</summary>
    public OperationResult<TerminalSession> Find(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (_gate)
        {
            return _sessions.Find(s => s.Id == id) is { } session
                ? OperationResult.Success(session)
                : OperationResult<TerminalSession>.Failure(ErrorCodes.NotFound, $"No open terminal has the id '{id}'.");
        }
    }

    public OperationResult<TerminalSession> Select(string id)
    {
        var found = Find(id);
        if (!found.IsSuccess)
        {
            return found;
        }

        bool changed;
        lock (_gate)
        {
            // Closed between the lookup and here: the selection stays where closing left it.
            if (!_sessions.Contains(found.Value))
            {
                return OperationResult<TerminalSession>.Failure(ErrorCodes.NotFound, $"No open terminal has the id '{id}'.");
            }

            changed = !ReferenceEquals(_selected, found.Value);
            _selected = found.Value;
        }

        if (changed)
        {
            Changed?.Invoke();
        }

        return found;
    }

    /// <summary>Closes the session (ending its shell's process tree) and removes it from the list.</summary>
    public OperationResult<Unit> Close(string id)
    {
        var found = Find(id);
        if (!found.IsSuccess)
        {
            return OperationResult<Unit>.Failure(found.Error);
        }

        found.Value.Close();
        return OperationResult.Success();
    }

    /// <summary>Closes every session; no shell outlives the service. Later <see cref="Create"/> calls fail.</summary>
    public void Dispose()
    {
        TerminalSession[] sessions;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            sessions = [.. _sessions];
        }

        foreach (var session in sessions)
        {
            session.Close();
        }
    }

    /// <summary>Drops a session from the list once it is closed, by whichever path, and moves the selection to the newest remaining one.</summary>
    private void OnSessionChanged(TerminalSession session)
    {
        if (session.State != TerminalState.Closed)
        {
            return;
        }

        lock (_gate)
        {
            if (!_sessions.Remove(session))
            {
                return;
            }

            if (ReferenceEquals(_selected, session))
            {
                _selected = _sessions.Count > 0 ? _sessions[^1] : null;
            }
        }

        session.Changed -= OnSessionChanged;
        Changed?.Invoke();
    }

    /// <summary>The caller's overrides plus the terminal type the emulator implements, unless the caller set its own.</summary>
    private static Dictionary<string, string?> TerminalEnvironment(IReadOnlyDictionary<string, string?>? overrides)
    {
        var environment = new Dictionary<string, string?>
        {
            ["TERM"] = TerminalScreen.TerminalType,
            ["COLORTERM"] = "truecolor",
        };
        foreach (var (name, value) in overrides ?? new Dictionary<string, string?>())
        {
            environment[name] = value;
        }

        return environment;
    }

    private static OperationResult<TerminalSession> Disposed() =>
        OperationResult<TerminalSession>.Failure(ErrorCodes.InvalidState, "The terminal service is shut down.");
}
