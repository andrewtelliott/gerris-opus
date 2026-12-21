using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>File mutation tool rows (G-248): rename, move, copy and delete share the editor's registry and open documents.</summary>
internal static class FileMutationTools
{
    private const string RenamePathArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"path":{"type":"string","minLength":1},"newName":{"type":"string","minLength":1}},"required":["workspaceId","path","newName"],"additionalProperties":false}""";
    private const string MovePathArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"source":{"type":"string","minLength":1},"destination":{"type":"string","minLength":1}},"required":["workspaceId","source","destination"],"additionalProperties":false}""";
    private const string DeletePathArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"path":{"type":"string","minLength":1},"recursive":{"type":"boolean"}},"required":["workspaceId","path"],"additionalProperties":false}""";

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("rename_path", RenamePathArguments, McpToolAdapters.Sync(RenamePath), FileMutationToolsJson.Default.FileEntryInfo),
        new("move_path", MovePathArguments, McpToolAdapters.Sync(MovePath), FileMutationToolsJson.Default.FileEntryInfo),
        new("copy_path", MovePathArguments, McpToolAdapters.Sync(CopyPath), FileMutationToolsJson.Default.FileEntryInfo),
        new("delete_path", DeletePathArguments, McpToolAdapters.Sync(DeletePath), McpJsonContext.Default.Unit),
    ];

    private static CallToolResult RenamePath(McpToolCall call) =>
        call.WithWorkspace(FileMutationToolsJson.Default.RenamePathArgs, (args, workspace) =>
            HistoryRefusal(workspace, args.Path) is { } refusal
                ? McpResults.Failure(refusal)
                : McpResults.From(FileEntryInfo.FromResult(workspace.Operations.Rename(args.Path, args.NewName)), FileMutationToolsJson.Default.FileEntryInfo));

    private static CallToolResult MovePath(McpToolCall call) =>
        call.WithWorkspace(FileMutationToolsJson.Default.MovePathArgs, (args, workspace) =>
            HistoryRefusal(workspace, args.Source) is { } refusal
                ? McpResults.Failure(refusal)
                : McpResults.From(FileEntryInfo.FromResult(workspace.Operations.Move(args.Source, args.Destination)), FileMutationToolsJson.Default.FileEntryInfo));

    private static CallToolResult CopyPath(McpToolCall call) =>
        call.WithWorkspace(FileMutationToolsJson.Default.MovePathArgs, (args, workspace) =>
            McpResults.From(FileEntryInfo.FromResult(workspace.Operations.Copy(args.Source, args.Destination)), FileMutationToolsJson.Default.FileEntryInfo));

    private static CallToolResult DeletePath(McpToolCall call) =>
        call.WithWorkspace(FileMutationToolsJson.Default.DeletePathArgs, (args, workspace) =>
            (args.Recursive ?? false) && HistoryRefusal(workspace, args.Path) is { } refusal
                ? McpResults.Failure(refusal)
                : McpResults.From(workspace.Operations.Delete(args.Path, args.Recursive ?? false)));

    /// <summary>
    /// Refusal for an MCP removal or move that would take repository history with it: the workspace root, or a
    /// directory whose subtree holds a <c>.git</c> directory. The desktop may still do it after its confirmation.
    /// </summary>
    private static OperationError? HistoryRefusal(Workspace workspace, string path)
    {
        var holds = workspace.Operations.HoldsRepositoryHistory(path);
        if (!holds.IsSuccess)
        {
            return holds.Error;
        }

        return holds.Value
            ? new OperationError(ErrorCodes.PermissionDenied, $"'{path}' holds repository history (a .git directory or the workspace root); MCP cannot remove or move it.",
                new Dictionary<string, string> { ["reason"] = "git_metadata" })
            : null;
    }
}

/// <summary>Arguments of <c>rename_path</c>: <c>newName</c> is one name in the same folder, never a path.</summary>
internal sealed record RenamePathArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
    public required string Path { get; init; }
    public required string NewName { get; init; }
}

/// <summary>Arguments of <c>move_path</c> and <c>copy_path</c>: workspace-relative source and destination.</summary>
internal sealed record MovePathArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
    public required string Source { get; init; }
    public required string Destination { get; init; }
}

/// <summary>Arguments of <c>delete_path</c>: a non-empty directory needs <c>recursive</c>.</summary>
internal sealed record DeletePathArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
    public required string Path { get; init; }
    public bool? Recursive { get; init; }
}

/// <summary>Source-generated JSON contract for the file mutation tools (NativeAOT-safe; same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RenamePathArgs))]
[JsonSerializable(typeof(MovePathArgs))]
[JsonSerializable(typeof(DeletePathArgs))]
[JsonSerializable(typeof(FileEntryInfo))]
internal sealed partial class FileMutationToolsJson : JsonSerializerContext;
