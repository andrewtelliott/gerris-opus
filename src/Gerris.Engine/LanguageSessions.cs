using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Languages.Definitions;
using Gerris.Languages.Lsp;
using Gerris.Languages.Providers;

namespace Gerris.Engine;

/// <summary>
/// The engine's language-server sessions, shared by every host: one <see cref="LanguageServerSession"/> per
/// (workspace root, language), so the UI and MCP act on one server and one document state. Creating a session starts
/// nothing; the server starts on the session's first request. The provider of a document is its language definition's
/// <c>LanguageServer</c>; a language without one fails with <c>provider_unavailable</c> and <c>reason = no_server</c>.
/// Trust is read on every lookup: an untrusted root fails with <c>permission_denied</c> and its sessions are closed, so
/// a revoked trust stops that root's servers at the next use.
/// </summary>
public sealed class LanguageSessions : IAsyncDisposable
{
    /// <summary>The <c>reason</c> of a <c>provider_unavailable</c> failure for a language with no server configured.</summary>
    public const string NoServer = "no_server";

    /// <summary>The <c>reason</c> of a <c>permission_denied</c> failure for an untrusted workspace root.</summary>
    public const string WorkspaceUntrusted = "workspace_untrusted";

    private readonly LanguageRegistry _languages;
    private readonly LanguageServerHost _host;
    private readonly Func<WorkspaceRoot, bool> _isTrusted;
    private readonly object _gate = new();
    private readonly Dictionary<(string Root, string Language), LanguageServerSession> _sessions = new();
    private bool _disposed;

    /// <summary>Creates the registry; nothing starts until <see cref="GetAsync"/>.</summary>
    /// <param name="languages">Language definitions; the server of a document is its language's <c>LanguageServer</c>.</param>
    /// <param name="host">Starts, shares and stops the server processes.</param>
    /// <param name="isTrusted">The engine's trust decision for a workspace root, read on every lookup.</param>
    public LanguageSessions(LanguageRegistry languages, LanguageServerHost host, Func<WorkspaceRoot, bool> isTrusted)
    {
        _languages = languages ?? throw new ArgumentNullException(nameof(languages));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _isTrusted = isTrusted ?? throw new ArgumentNullException(nameof(isTrusted));
    }

    /// <summary>
    /// The session that serves <paramref name="path"/> in <paramref name="root"/>, created on first use and returned
    /// unchanged afterwards. Fails with <c>permission_denied</c> (and closes the root's sessions) when the root is not
    /// trusted, and with <c>provider_unavailable</c> (<c>reason = no_server</c>) when the language has no server.
    /// </summary>
    public async Task<OperationResult<LanguageServerSession>> GetAsync(WorkspaceRoot root, AbsolutePath path)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!_isTrusted(root))
        {
            await CloseWorkspaceAsync(root).ConfigureAwait(false);
            return OperationResult<LanguageServerSession>.Failure(ErrorCodes.PermissionDenied,
                "The workspace is not trusted, so its language servers do not start.",
                new Dictionary<string, string> { ["reason"] = WorkspaceUntrusted });
        }

        var language = _languages.Detect(path.Value);
        if (language.LanguageServer is not { } command)
        {
            return OperationResult<LanguageServerSession>.Failure(ErrorCodes.ProviderUnavailable,
                $"Language '{language.Id}' has no language server configured.",
                new Dictionary<string, string> { ["reason"] = NoServer, ["language"] = language.Id });
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return OperationResult<LanguageServerSession>.Failure(ErrorCodes.InvalidState, "The language sessions are closed.");
            }

            var key = (root.Path.Value, language.Id);
            if (!_sessions.TryGetValue(key, out var session))
            {
                // Trust was just checked, so the workspace is trusted for the resolver as well.
                session = new LanguageServerSession(_host, language.Id, new LanguageServerAdapter(command, language.Origin), new ProviderWorkspace(root, IsTrusted: true));
                _sessions.Add(key, session);
            }

            return OperationResult<LanguageServerSession>.Success(session);
        }
    }

    /// <summary>Forwards a close of <paramref name="path"/> to the sessions of <paramref name="root"/> that hold it open.</summary>
    public async Task DocumentClosedAsync(WorkspaceRoot root, AbsolutePath path)
    {
        foreach (var session in SessionsOf(root))
        {
            await session.CloseDocumentAsync(path).ConfigureAwait(false);
        }
    }

    /// <summary>Stops and forgets every session of <paramref name="root"/>; the next lookup starts a new one.</summary>
    public async Task CloseWorkspaceAsync(WorkspaceRoot root)
    {
        foreach (var session in TakeSessionsOf(root))
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Stops every session and refuses further lookups.</summary>
    public async ValueTask DisposeAsync()
    {
        List<LanguageServerSession> taken;
        lock (_gate)
        {
            _disposed = true;
            taken = _sessions.Values.ToList();
            _sessions.Clear();
        }

        foreach (var session in taken)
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
