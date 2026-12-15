namespace Gerris.Mcp;

/// <summary>
/// What an MCP client may do. A session is granted a set of scopes; a tool is callable when the grant contains
/// every scope the tool requires (<see cref="McpToolCatalog.IsAllowed"/>). Scopes are independent: none implies
/// another, so a client that should read and edit is granted <c>Read | Edit</c>.
/// </summary>
/// <remarks>
/// <para>How <see cref="McpToolCatalog"/> assigns them:</para>
/// <list type="bullet">
/// <item><see cref="Read"/>: inspect state without changing it: workspace, documents, syntax, language-server
/// answers, Git queries, configurations, statuses, captured output and the state of a stopped debuggee (threads,
/// frames, scopes, variables). Opening a document, and closing one that has no unsaved changes, also need only this.</item>
/// <item><see cref="Edit"/>: change files, document text or the Git repository (branches, index, commits).</item>
/// <item><see cref="Debug"/>: steer a debug session that already exists: breakpoints, pause, continue, step, stop.</item>
/// <item><see cref="Execute"/>: run code: builds, tests, programs, terminals and registered commands. Anything that
/// makes a debugger start a program or evaluate an expression needs <c>Debug | Execute</c>, because expressions
/// (including breakpoint conditions, watches and values written into the debuggee) can have side effects.</item>
/// <item><see cref="Configure"/>: change what Gerris itself works on or with: the workspace root, settings, the
/// startup project and language providers.</item>
/// </list>
/// <para>
/// Scopes gate MCP tools only. Path confinement, workspace execution trust and provider trust are enforced by the
/// shared services whatever the scopes are.
/// </para>
/// </remarks>
[Flags]
public enum McpScopes
{
    None = 0,
    Read = 1 << 0,
    Edit = 1 << 1,
    Debug = 1 << 2,
    Execute = 1 << 3,
    Configure = 1 << 4,
    All = Read | Edit | Debug | Execute | Configure,
}
