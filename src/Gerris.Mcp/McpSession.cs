using System.Security.Cryptography;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;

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
public sealed class McpSession
{
    /// <summary>Upper bound on remembered workspace ids; bounds memory when an agent keeps reopening workspaces.</summary>
    public const int MaxIssuedIds = 64;

    private readonly GerrisEngine _engine;
    private readonly string _authorizedKey;
    private readonly Lock _gate = new();
    private readonly List<(string Id, Workspace Workspace)> _issued = [];
    private (string Id, Workspace Workspace)? _current;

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

    /// <summary>The profile this session was opened with.</summary>
    public McpProfile Profile { get; }

    /// <summary>The scopes granted by <see cref="Profile"/>.</summary>
    public McpScopes Scopes { get; }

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

            if (_current is not { } current || !ReferenceEquals(current.Workspace, workspace))
            {
                current = (Mint(), workspace);
                _issued.Add(current);
                if (_issued.Count > MaxIssuedIds)
                {
                    _issued.RemoveAt(0);
                }

                _current = current;
            }

            return OperationResult<WorkspaceDescription>.Success(new WorkspaceDescription(current.Id, workspace.Root.Path.Value));
        }
    }

    /// <summary>Resolves an id this session issued to the workspace it names, after the checks in the class remarks.</summary>
    public OperationResult<Workspace> Resolve(string workspaceId)
    {
        lock (_gate)
        {
            var index = _issued.FindIndex(entry => string.Equals(entry.Id, workspaceId, StringComparison.Ordinal));
            if (index < 0)
            {
                return OperationResult<Workspace>.Failure(ErrorCodes.NotFound, "Workspace id is not known to this session.");
            }

            var workspace = _issued[index].Workspace;
            if (workspace.IsClosed || !ReferenceEquals(workspace, _engine.Workspaces.Current))
            {
                return OperationResult<Workspace>.Failure(
                    ErrorCodes.InvalidState,
                    "The workspace this id names is no longer open. Call get_workspace for the current one.",
                    new Dictionary<string, string> { ["reason"] = "stale_workspace" });
            }

            return IsAuthorized(workspace)
                ? OperationResult<Workspace>.Success(workspace)
                : Forbidden<Workspace>(workspace);
        }
    }

    private bool IsAuthorized(Workspace workspace) => _engine.PathRules.Key(workspace.Root.Path) == _authorizedKey;

    private static OperationResult<T> Forbidden<T>(Workspace workspace) =>
        OperationResult<T>.Failure(
            ErrorCodes.PermissionDenied,
            "The open workspace is outside this session's authorized root.",
            new Dictionary<string, string> { ["root"] = workspace.Root.Path.Value });

    private static string Mint() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
