using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Platform.Processes;

namespace Gerris.Tools.Terminals;

/// <summary>
/// Starts a debug adapter's <c>runInTerminal</c> request as a terminal session. Create one for each debug session the
/// host starts and dispose it with that session: it closes every terminal it started, so the debuggee ends with the
/// session or with the engine. Each launch takes the host's trust decision, requires the working directory to resolve
/// inside the workspace, and runs the argv vector directly, never through a shell. Environment entries with a null
/// value are unset in the launched program.
/// </summary>
public sealed class RunInTerminalLauncher : IDisposable
{
    private readonly WorkspaceRoot _root;
    private readonly Func<WorkspaceRoot, bool> _isTrusted;
    private readonly TerminalService _terminals;
    private readonly object _gate = new();
    private readonly List<TerminalSession> _sessions = [];
    private bool _disposed;

    /// <param name="root">The workspace the working directory must resolve inside.</param>
    /// <param name="isTrusted">The host's execution trust decision, evaluated on every launch.</param>
    /// <param name="terminals">The terminal service the program is started in.</param>
    public RunInTerminalLauncher(WorkspaceRoot root, Func<WorkspaceRoot, bool> isTrusted, TerminalService terminals)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _isTrusted = isTrusted ?? throw new ArgumentNullException(nameof(isTrusted));
        _terminals = terminals ?? throw new ArgumentNullException(nameof(terminals));
    }

    /// <summary>
    /// Starts <paramref name="arguments"/>[0] with the rest as its arguments, in a new terminal. The result is the
    /// program's process id. Failures start nothing: <c>permission_denied</c> when the workspace is untrusted,
    /// <c>outside_workspace</c> or <c>not_found</c> for a working directory, <c>invalid_argument</c> without a program.
    /// </summary>
    public OperationResult<int> Launch(string cwd, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment, string? title)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(environment);
        if (!_isTrusted(_root))
        {
            return OperationResult<int>.Failure(ErrorCodes.PermissionDenied, "This workspace is not trusted for running commands; nothing was started.");
        }

        if (arguments.Count == 0 || string.IsNullOrWhiteSpace(arguments[0]))
        {
            return OperationResult<int>.Failure(ErrorCodes.InvalidArgument, "runInTerminal needs a program as the first argument.");
        }

        var directory = _root.Resolve(cwd);
        if (!directory.IsSuccess)
        {
            return OperationResult<int>.Failure(directory.Error);
        }

        var path = directory.Value.Absolute.Value;
        if (!Directory.Exists(path))
        {
            return OperationResult<int>.Failure(ErrorCodes.NotFound, $"Working directory '{cwd}' is not a directory.");
        }

        var spec = new ProcessSpec(
            arguments[0],
            arguments.Skip(1).ToArray(),
            path,
            environment.Count == 0 ? null : new Dictionary<string, string?>(environment));
        // Adapter-started programs never take the user's selection: the panel moves focus only on a user choice.
        var started = _terminals.Create(new TerminalStartOptions(Shell: spec, Title: title), select: false);
        if (!started.IsSuccess)
        {
            return OperationResult<int>.Failure(started.Error);
        }

        lock (_gate)
        {
            if (_disposed)
            {
                started.Value.Close();
                return OperationResult<int>.Failure(ErrorCodes.InvalidState, "The debug session that requested this terminal has ended.");
            }

            _sessions.Add(started.Value);
        }

        return OperationResult.Success(started.Value.ProcessId);
    }

    /// <summary>Closes every terminal this launcher started, ending their processes. Safe to call repeatedly.</summary>
    public void Dispose()
    {
        List<TerminalSession> sessions;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            sessions = [.. _sessions];
            _sessions.Clear();
        }

        foreach (var session in sessions)
        {
            session.Close();
        }
    }
}
