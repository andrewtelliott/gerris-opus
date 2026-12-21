using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Security;
using Gerris.Core.Workspaces;
using Gerris.Languages.Definitions;
using Gerris.Languages.Lsp;
using Gerris.Languages.Providers;

namespace Gerris.Engine;

/// <summary>
/// The state of a document's language server as <see cref="LanguageSessions.StatusOf"/> reports it. <see cref="Failure"/>
/// is the session's last failure, null when none.
/// </summary>
public sealed record LanguageServerStatus(string LanguageId, bool HasServer, bool Trusted, bool IsRunning, OperationError? Failure);

/// <summary>
/// The engine's language-server sessions, shared by every host: one <see cref="LanguageServerSession"/> per
/// (workspace root, language), so the UI and MCP act on one server and one document state. Creating a session starts
/// nothing; the server starts on the session's first request. The provider of a document is its language definition's
/// <c>LanguageServer</c>; a language without one fails with <c>provider_unavailable</c> and <c>reason = no_server</c>.
/// Trust comes from the trust store: a lookup for an untrusted root fails with <c>permission_denied</c>, and a revoke
/// closes that root's sessions at once, without waiting for a lookup. Background closes that fail are reported through
/// <see cref="Faulted"/>; the failing session is forgotten either way.
/// </summary>
public sealed class LanguageSessions : IAsyncDisposable
{
    /// <summary>The <c>reason</c> of a <c>provider_unavailable</c> failure for a language with no server configured.</summary>
    public const string NoServer = "no_server";

    /// <summary>The <c>reason</c> of a <c>permission_denied</c> failure for an untrusted workspace root.</summary>
    public const string WorkspaceUntrusted = "workspace_untrusted";

    private readonly LanguageRegistry _languages;
    private readonly LanguageServerHost _host;
    private readonly WorkspaceTrustStore? _trust;
    private readonly object _gate = new();
    private readonly Dictionary<(string Root, string Language), LanguageServerSession> _sessions = new();
    private readonly TimeProvider _time;
    private readonly ITimer? _sweep;
    private bool _disposed;
    private volatile Task _lastSweep = Task.CompletedTask;

    /// <summary>Creates the registry; nothing starts until <see cref="GetAsync"/>.</summary>
    /// <param name="languages">Language definitions; the server of a document is its language's <c>LanguageServer</c>.</param>
    /// <param name="host">Starts, shares and stops the server processes.</param>
    /// <param name="trust">The trust store; null (no data directory) means no workspace is trusted.</param>
    /// <param name="idleTimeout">How long a server may sit without requests or unsaved edits before it is shut down; null means servers are never shut down for idleness.</param>
    /// <param name="time">The clock for idle checks and the sweep; null means the system clock.</param>
    public LanguageSessions(LanguageRegistry languages, LanguageServerHost host, WorkspaceTrustStore? trust, TimeSpan? idleTimeout = null, TimeProvider? time = null)
    {
        _languages = languages ?? throw new ArgumentNullException(nameof(languages));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _trust = trust;
        _time = time ?? TimeProvider.System;
        if (idleTimeout is { } idle)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(idle, TimeSpan.Zero);
            _sweep = _time.CreateTimer(_ => _lastSweep = Sweep(idle), null, idle, idle);
        }
        if (_trust is not null)
        {
            _trust.Changed += OnTrustChanged;
        }
    }

    /// <summary>
    /// Raised when a background close fails: a session's <c>didClose</c> or its disposal on a revoke. The session is
    /// forgotten before the close starts, so the failure has no further effect on lookups.
    /// </summary>
    public event Action<Exception>? Faulted;

    /// <summary>
    /// Raised when a session's published diagnostics change for <paramref name="path"/> in <paramref name="root"/>: a publish, or
    /// a clear on close, restart, an unrequested exit, or revoke. It runs on the thread that made the change, outside the
    /// registry's lock. Read the result through <c>LanguageFeatures.DiagnosticEntriesOf</c>.
    /// </summary>
    public event Action<WorkspaceRoot, AbsolutePath>? DiagnosticsChanged;

    /// <summary>
    /// The session that serves <paramref name="path"/> in <paramref name="root"/>, created on first use and returned
    /// unchanged afterwards. Fails with <c>permission_denied</c> when the root is not trusted, and with
    /// <c>provider_unavailable</c> (<c>reason = no_server</c>) when the language has no server.
    /// </summary>
    public Task<OperationResult<LanguageServerSession>> GetAsync(WorkspaceRoot root, AbsolutePath path)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!IsTrusted(root))
        {
            return Task.FromResult(OperationResult<LanguageServerSession>.Failure(ErrorCodes.PermissionDenied,
                "The workspace is not trusted, so its language servers do not start.",
                new Dictionary<string, string> { ["reason"] = WorkspaceUntrusted }));
        }

        var language = _languages.Detect(path.Value);
        if (language.LanguageServer is not { } command)
        {
            return Task.FromResult(OperationResult<LanguageServerSession>.Failure(ErrorCodes.ProviderUnavailable,
                $"Language '{language.Id}' has no language server configured.",
                new Dictionary<string, string> { ["reason"] = NoServer, ["language"] = language.Id }));
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return Task.FromResult(OperationResult<LanguageServerSession>.Failure(ErrorCodes.InvalidState, "The language sessions are closed."));
            }

            var key = (root.Path.Value, language.Id);
            if (!_sessions.TryGetValue(key, out var session))
            {
                // Trust was just checked, so the workspace is trusted for the resolver as well.
                session = new LanguageServerSession(_host, language.Id, new LanguageServerAdapter(command, language.LanguageServerCommandOrigin), new ProviderWorkspace(root, IsTrusted: true), _time);
                session.DiagnosticsChanged += path => DiagnosticsChanged?.Invoke(root, path);
                _sessions.Add(key, session);
            }

            return Task.FromResult(OperationResult<LanguageServerSession>.Success(session));
        }
    }

    /// <summary>
    /// The state of the language server that serves <paramref name="path"/> in <paramref name="root"/>. It never starts a
    /// server or creates a session: with no session yet, <see cref="LanguageServerStatus.IsRunning"/> is false.
    /// </summary>
    public LanguageServerStatus StatusOf(WorkspaceRoot root, AbsolutePath path)
    {
        ArgumentNullException.ThrowIfNull(root);
        var language = _languages.Detect(path.Value);
        var hasServer = language.LanguageServer is not null;
        var trusted = IsTrusted(root);
        lock (_gate)
        {
            if (_sessions.TryGetValue((root.Path.Value, language.Id), out var session))
            {
                return new LanguageServerStatus(language.Id, hasServer, trusted, session.IsRunning, session.Failure);
            }
        }

        return new LanguageServerStatus(language.Id, hasServer, trusted, false, null);
    }

    /// <summary>
    /// Forwards a close of <paramref name="path"/> to the sessions of <paramref name="root"/>. Runs in the background; a
    /// failure is raised through <see cref="Faulted"/>.
    /// </summary>
    public void DocumentClosed(WorkspaceRoot root, AbsolutePath path)
    {
        foreach (var session in SessionsOf(root))
        {
            Observe(session.CloseDocumentAsync(path));
        }
    }

    /// <summary>
    /// Forwards a save of the document at <paramref name="path"/> to the sessions of <paramref name="root"/>, which send
    /// <c>didSave</c> to servers that asked for save notifications. Runs in the background; a failure is raised through
    /// <see cref="Faulted"/>.
    /// </summary>
    public void DocumentSaved(WorkspaceRoot root, AbsolutePath path, SavePoint savePoint)
    {
        foreach (var session in SessionsOf(root))
        {
            Observe(session.NotifySavedAsync(path, savePoint));
        }
    }

    /// <summary>
    /// Forwards a batch of workspace file events to the sessions of <paramref name="root"/>. Only running servers hear about
    /// them, so no server starts for a file event; each session filters the batch by its server's registered watchers. Runs
    /// in the background; a failure is raised through <see cref="Faulted"/>.
    /// </summary>
    public void FilesChanged(WorkspaceRoot root, IReadOnlyList<FileChange> batch)
    {
        foreach (var session in SessionsOf(root))
        {
            Observe(session.NotifyFilesChangedAsync(root, batch));
        }
    }

    /// <summary>
    /// Restarts the language server that serves <paramref name="path"/> in <paramref name="root"/>, keeping its open documents.
    /// Trust and the language's server are checked first, as for <see cref="GetAsync"/>; nothing restarts for an untrusted root.
    /// </summary>
    public async Task<OperationResult<Unit>> RestartAsync(WorkspaceRoot root, AbsolutePath path, CancellationToken cancellationToken = default)
    {
        var session = await GetAsync(root, path).ConfigureAwait(false);
        if (!session.IsSuccess)
        {
            return OperationResult<Unit>.Failure(session.Error);
        }

        return await session.Value!.RestartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops and forgets every session of <paramref name="root"/>; the next lookup starts a new one.</summary>
    public Task CloseWorkspaceAsync(WorkspaceRoot root) => CloseAllAsync(TakeSessionsOf(root));

    /// <summary>Stops every session and refuses further lookups; unsubscribes from the trust store.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_trust is not null)
        {
            _trust.Changed -= OnTrustChanged;
        }

        List<LanguageServerSession> taken;
        lock (_gate)
        {
            _disposed = true;
            _sweep?.Dispose();
            taken = _sessions.Values.ToList();
            _sessions.Clear();
        }

        foreach (var session in taken)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private bool IsTrusted(WorkspaceRoot root) => _trust?.IsTrusted(root) ?? false;

    // Shuts down every session that has been idle for the configured time. Each session decides under its own turn
    // whether it is busy or has unsaved changes, so an active request or a pending edit keeps its server running.
    // Returns the sweep's completion; failures are raised through Faulted.
    private async Task Sweep(TimeSpan idle)
    {
        List<LanguageServerSession> sessions;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            sessions = _sessions.Values.ToList();
        }

        var sweeps = new Task[sessions.Count];
        for (var i = 0; i < sessions.Count; i++)
        {
            sweeps[i] = sessions[i].TryIdleShutdownAsync(idle);
        }

        try
        {
            await Task.WhenAll(sweeps).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Faulted?.Invoke(exception.GetBaseException());
        }
    }

    /// <summary>The most recent idle sweep (test seam: completes when the sweep's shutdowns finish).</summary>
    internal Task LastSweep => _lastSweep;

    private void OnTrustChanged(WorkspaceRoot root)
    {
        if (!IsTrusted(root))
        {
            // The sessions leave the registry here, before the close starts, so a grant right after can not reach them.
            Observe(CloseWorkspaceAsync(root));
        }
    }

    private void Observe(Task task) => task.ContinueWith(
        done => Faulted?.Invoke(done.Exception!.GetBaseException()),
        TaskContinuationOptions.OnlyOnFaulted);

    private static async Task CloseAllAsync(List<LanguageServerSession> sessions)
    {
        foreach (var session in sessions)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private List<LanguageServerSession> SessionsOf(WorkspaceRoot root)
    {
        lock (_gate)
        {
            return _sessions.Where(entry => entry.Key.Root == root.Path.Value).Select(entry => entry.Value).ToList();
        }
    }

    private List<LanguageServerSession> TakeSessionsOf(WorkspaceRoot root)
    {
        lock (_gate)
        {
            var keys = _sessions.Keys.Where(key => key.Root == root.Path.Value).ToList();
            var taken = new List<LanguageServerSession>(keys.Count);
            foreach (var key in keys)
            {
                taken.Add(_sessions[key]);
                _sessions.Remove(key);
            }

            return taken;
        }
    }
}
