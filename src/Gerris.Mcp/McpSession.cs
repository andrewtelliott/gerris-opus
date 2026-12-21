using System.Security.Cryptography;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Tools.Execution;
using Gerris.Tools.Terminals;
using Gerris.Tools.Testing;

namespace Gerris.Mcp;

/// <summary>What one MCP connection is allowed to see and change.</summary>
/// <param name="AuthorizedRoot">The only workspace root this session may use; any other open workspace is refused.</param>
/// <param name="Profile">The scopes granted to the session (see <see cref="McpProfiles"/>).</param>
public sealed record McpSessionOptions(string AuthorizedRoot, McpProfile Profile);

/// <summary>Result of <c>get_workspace</c>: the opaque id every workspace-bound tool requires, and the root it names.</summary>
/// <param name="WorkspaceId">Random 128-bit id, issued to this session for one open workspace instance.</param>
/// <param name="Root">Absolute path of the workspace root.</param>
public sealed record WorkspaceDescription(string WorkspaceId, string Root);

/// <summary>
/// One MCP connection's binding to the engine's shared workspace (G-235). Tools never receive a workspace from the
/// client directly: they name a <c>workspaceId</c> this session issued, and the session resolves it to the same
/// <see cref="Workspace"/> instance the desktop UI uses.
/// </summary>
/// <remarks>
/// <para>Id rules:</para>
/// <list type="bullet">
/// <item>Ids are random 128-bit values, so one session cannot guess another session's id; an id issued to another
/// session is not known here and yields <c>not_found</c>.</item>
/// <item>One id is issued per open <see cref="Workspace"/> instance: repeated <c>get_workspace</c> calls return the
/// same id while that workspace is current.</item>
/// <item>An id whose workspace was closed or replaced is <c>invalid_state</c> with <c>reason=stale_workspace</c>.</item>
/// <item>A current workspace whose root is not the authorized root is <c>permission_denied</c>.</item>
/// </list>
/// <para>
/// Issued ids are kept for at most <see cref="MaxIssuedIds"/> workspace instances; the oldest is forgotten first, and a
/// forgotten id is <c>not_found</c>.
/// </para>
/// </remarks>
public sealed class McpSession : IDisposable
{
    /// <summary>Upper bound on remembered workspace ids; bounds memory when an agent keeps reopening workspaces.</summary>
    public const int MaxIssuedIds = 64;

    private readonly GerrisEngine _engine;
    private readonly string _authorizedKey;
    private readonly Lock _gate = new();
    private readonly McpTransactions _transactions = new();
    private readonly McpOperations _operations = new(TimeProvider.System, TimeSpan.FromMinutes(10));

    /// <summary>The background operations this session started (G-278); disposed by <see cref="Dispose"/>.</summary>
    internal McpOperations Operations => _operations;

    // Ids only: a remembered id names a workspace that may be closed, so it must not keep that workspace alive.
    private readonly HashSet<string> _issued = new(StringComparer.Ordinal);
    private readonly Queue<string> _issueOrder = new();
    // The one workspace this session currently names, held weakly so a closed workspace can be collected.
    private (string Id, WeakReference<Workspace> Workspace)? _current;

    /// <summary>Binds a session to <paramref name="engine"/>; <see cref="McpSessionOptions.AuthorizedRoot"/> must be an existing directory.</summary>
    /// <exception cref="ArgumentException">The authorized root is not a usable workspace root.</exception>
    public McpSession(GerrisEngine engine, McpSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        var root = WorkspaceRoot.Open(options.AuthorizedRoot);
        if (!root.IsSuccess)
        {
            throw new ArgumentException($"Authorized root is not a workspace root: {root.Error}", nameof(options));
        }

        _engine = engine;
        Profile = options.Profile;
        Scopes = McpProfiles.ScopesOf(options.Profile);
        _authorizedKey = engine.PathRules.Key(root.Value.Path);
    }

    /// <summary>Test runs this session started, by session-owned id (G-272). Runs of other sessions are not observable here; a run's results directory is released when it leaves this registry or the session ends.</summary>
    internal McpOwnedRuns<OwnedTestRun> TestRuns { get; } = new(run => run.Run.IsFinished, run => run.Release());

    /// <summary>Test listings this session discovered (G-272), by session-owned id: <c>discover_tests</c> pages them without discovering again.</summary>
    internal McpOwnedRuns<IReadOnlyList<string>> Discoveries { get; } = new(_ => true);

    /// <summary>The profile this session was opened with.</summary>
    public McpProfile Profile { get; }

    /// <summary>The engine this session serves; the tool handlers use its shared services (the same instances as the UI).</summary>
    internal GerrisEngine Engine => _engine;

    /// <summary>The scopes granted by <see cref="Profile"/>.</summary>
    public McpScopes Scopes { get; }

    /// <summary>The edit transactions this session has open (G-277); released by <see cref="Dispose"/>.</summary>
    internal McpTransactions Transactions => _transactions;

    /// <summary>The runs (builds, test runs, processes) this session started; released and stopped by <see cref="Dispose"/>.</summary>
    internal McpOwnedRuns<ExecutionTools.OwnedExecution> Runs { get; } =
        new(run => run.Operation.Snapshot().State != ExecutionState.Running);

    /// <summary>Terminals this session started (G-275), by session-owned id. Other terminals, including the user's, are not observable here; closing one ends its shell.</summary>
    internal McpOwnedRuns<TerminalSession> OwnedTerminals { get; } =
        new(session => session.State == TerminalState.Closed, session => session.Close());

    /// <summary>Owner key this session starts <see cref="McpOperations"/> work under; <see cref="Close"/> cancels it.</summary>
    public string Owner { get; } = Mint();

    /// <summary>
    /// Ends the session: cancels and forgets every operation it started (<see cref="McpOperations.CancelOwner"/>), then
    /// releases what it still holds (<see cref="Dispose"/>).
    /// </summary>
    public void Close(McpOperations operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        operations.CancelOwner(Owner);
        Dispose();
    }

    /// <summary>
    /// Rolls back and releases every transaction the session still holds, stops every build or program it still has
    /// going, and stops its test runs and removes their results directories.
    /// </summary>
    public void Dispose()
    {
        _transactions.Dispose();
        _operations.Dispose();
        foreach (var run in Runs.RemoveAll(this))
        {
            run.Stop();
        }

        TestRuns.ReleaseOwnedBy(this);
        OwnedTerminals.ReleaseOwnedBy(this);
    }

    /// <summary>Describes the current workspace and issues (or reissues) its id to this session.</summary>
    /// <returns><c>invalid_state</c> when no workspace is open; <c>permission_denied</c> when its root is not authorized.</returns>
    public OperationResult<WorkspaceDescription> GetWorkspace()
    {
        lock (_gate)
        {
            var workspace = _engine.Workspaces.Current;
            if (workspace is null || workspace.IsClosed)
            {
                return OperationResult<WorkspaceDescription>.Failure(ErrorCodes.InvalidState, "No workspace is open.");
            }

            if (!IsAuthorized(workspace))
            {
                return Forbidden<WorkspaceDescription>(workspace);
            }

            if (_current is not { } current || !current.Workspace.TryGetTarget(out var known) || !ReferenceEquals(known, workspace))
            {
                current = (Mint(), new WeakReference<Workspace>(workspace));
                Remember(current.Id);
                _current = current;
            }

            return OperationResult<WorkspaceDescription>.Success(new WorkspaceDescription(current.Id, workspace.Root.Path.Value));
        }
    }

    /// <summary>The id of the language <paramref name="path"/> is recognised as; <c>plaintext</c> when no definition matches.</summary>
    public string LanguageIdOf(string path) => _engine.Languages.Detect(path).Id;

    /// <summary>Resolves an id this session issued to the workspace it names, after the checks in the class remarks.</summary>
    public OperationResult<Workspace> Resolve(string workspaceId)
    {
        lock (_gate)
        {
            if (!_issued.Contains(workspaceId))
            {
                return OperationResult<Workspace>.Failure(ErrorCodes.NotFound, "Workspace id is not known to this session.");
            }

            var live = _current is { } current && current.Id == workspaceId && current.Workspace.TryGetTarget(out var known)
                && !known.IsClosed && ReferenceEquals(known, _engine.Workspaces.Current)
                ? known
                : null;
            if (live is null)
            {
                return OperationResult<Workspace>.Failure(
                    ErrorCodes.InvalidState,
                    "The workspace this id names is no longer open. Call get_workspace for the current one.",
                    new Dictionary<string, string> { ["reason"] = "stale_workspace" });
            }

            return IsAuthorized(live) ? OperationResult<Workspace>.Success(live) : Forbidden<Workspace>(live);
        }
    }

    /// <summary>
    /// Opens the authorized root as the engine's current workspace (the same instance the desktop UI sees), or returns it
    /// when it is already open. Any other root is <c>permission_denied</c>, before anything is opened.
    /// </summary>
    /// <returns>
    /// <c>invalid_state</c> when a different root is open (close it first); <c>not_found</c> when the root does not exist.
    /// </returns>
    public OperationResult<WorkspaceDescription> OpenWorkspace(string root)
    {
        var requested = WorkspaceRoot.Open(root);
        if (!requested.IsSuccess)
        {
            return OperationResult<WorkspaceDescription>.Failure(requested.Error);
        }

        if (_engine.PathRules.Key(requested.Value.Path) != _authorizedKey)
        {
            return OperationResult<WorkspaceDescription>.Failure(ErrorCodes.PermissionDenied,
                "Only this session's authorized root may be opened.",
                new Dictionary<string, string> { ["root"] = requested.Value.Path.Value });
        }

        var opened = _engine.Workspaces.Open(requested.Value.Path.Value, watch: true);
        return opened.IsSuccess ? GetWorkspace() : OperationResult<WorkspaceDescription>.Failure(opened.Error);
    }

    /// <summary>
    /// Closes the workspace that <paramref name="workspaceId"/> names. <paramref name="whenDirty"/> decides unsaved
    /// documents exactly as <see cref="WorkspaceService.Close"/> does (<c>Reject</c> refuses with <c>invalid_state</c>).
    /// </summary>
    public OperationResult<Unit> CloseWorkspace(string workspaceId, DirtyClosePolicy whenDirty)
    {
        var named = Resolve(workspaceId);
        if (!named.IsSuccess)
        {
            return OperationResult<Unit>.Failure(named.Error);
        }

        lock (_gate)
        {
            // Re-checked under the gate: the id must still name the current workspace when the close happens.
            if (!ReferenceEquals(_engine.Workspaces.Current, named.Value))
            {
                return OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "The workspace changed before it could be closed.",
                    new Dictionary<string, string> { ["reason"] = "stale_workspace" });
            }

            return _engine.Workspaces.Close(whenDirty);
        }
    }

    private bool IsAuthorized(Workspace workspace) => _engine.PathRules.Key(workspace.Root.Path) == _authorizedKey;

    private static OperationResult<T> Forbidden<T>(Workspace workspace) =>
        OperationResult<T>.Failure(
            ErrorCodes.PermissionDenied,
            "The open workspace is outside this session's authorized root.",
            new Dictionary<string, string> { ["root"] = workspace.Root.Path.Value });

    private void Remember(string id)
    {
        _issued.Add(id);
        _issueOrder.Enqueue(id);
        if (_issueOrder.Count > MaxIssuedIds)
        {
            _issued.Remove(_issueOrder.Dequeue());
        }
    }

    private static string Mint() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
