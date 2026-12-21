using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Workspace tool rows (G-235): the entry point that issues the <c>workspaceId</c> other tools require.</summary>
internal static class WorkspaceTools
{
    private const string NoArguments = """{"type":"object","properties":{},"additionalProperties":false}""";

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_workspace", NoArguments, McpToolAdapters.Sync(GetWorkspace)),
    ];

    private static CallToolResult GetWorkspace(McpToolCall call) =>
        McpResults.From(call.Session.GetWorkspace(), McpJsonContext.Default.WorkspaceDescription);
}
