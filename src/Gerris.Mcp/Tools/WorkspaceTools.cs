using System.Text.Json.Serialization;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>Workspace lifecycle tool rows (G-235, G-245): the entry point that issues the <c>workspaceId</c> other tools require.</summary>
internal static class WorkspaceTools
{
    private const string NoArguments = """{"type":"object","properties":{},"additionalProperties":false}""";
    private const string OpenArguments = """{"type":"object","properties":{"root":{"type":"string","minLength":1}},"required":["root"],"additionalProperties":false}""";
    private const string CloseArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"discardUnsaved":{"type":"boolean"}},"required":["workspaceId"],"additionalProperties":false}""";

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_workspace", NoArguments, McpToolAdapters.Sync(GetWorkspace)),
        new("open_workspace", OpenArguments, McpToolAdapters.Sync(OpenWorkspace)),
        new("close_workspace", CloseArguments, McpToolAdapters.Sync(CloseWorkspace)),
    ];

    private static CallToolResult GetWorkspace(McpToolCall call) =>
        McpResults.From(call.Session.GetWorkspace(), McpJsonContext.Default.WorkspaceDescription);

    private static CallToolResult OpenWorkspace(McpToolCall call)
    {
        var bound = call.Bind(WorkspaceToolsJson.Default.OpenWorkspaceArgs);
        return bound.IsSuccess
            ? McpResults.From(call.Session.OpenWorkspace(bound.Value.Root), McpJsonContext.Default.WorkspaceDescription)
            : McpResults.Failure(bound.Error);
    }

    private static CallToolResult CloseWorkspace(McpToolCall call)
    {
        var bound = call.Bind(WorkspaceToolsJson.Default.CloseWorkspaceArgs);
        if (!bound.IsSuccess)
        {
            return McpResults.Failure(bound.Error);
        }

        if (!bound.Value.DiscardUnsaved)
        {
            return McpResults.From(call.Session.CloseWorkspace(bound.Value.WorkspaceId, DirtyClosePolicy.Reject));
        }

        // Discarding unsaved edits destroys work, so it needs Edit on top of the Configure the tool already requires.
        if ((call.Session.Scopes & McpScopes.Edit) != McpScopes.Edit)
        {
            return McpResults.From(OperationResult<Unit>.Failure(ErrorCodes.PermissionDenied,
                "Discarding unsaved changes requires the edit scope."));
        }

        return McpResults.From(call.Session.CloseWorkspace(bound.Value.WorkspaceId, DirtyClosePolicy.Discard));
    }
}

/// <summary>Arguments of <c>open_workspace</c>: the root folder to open (must be the session's authorized root).</summary>
/// <param name="Root">Workspace root path, absolute or relative to the process directory.</param>
internal sealed record OpenWorkspaceArgs(string Root);

/// <summary>Arguments of <c>close_workspace</c>. <c>DiscardUnsaved</c> is the explicit consent to drop unsaved documents; it needs the edit scope.</summary>
/// <param name="WorkspaceId">The id <c>get_workspace</c> or <c>open_workspace</c> issued.</param>
/// <param name="DiscardUnsaved">True to close even with unsaved documents (requires the edit scope).</param>
internal sealed record CloseWorkspaceArgs(string WorkspaceId, bool DiscardUnsaved);

/// <summary>Source-generated JSON contract for the lifecycle tools (NativeAOT-safe; same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(OpenWorkspaceArgs))]
[JsonSerializable(typeof(CloseWorkspaceArgs))]
internal sealed partial class WorkspaceToolsJson : JsonSerializerContext;
