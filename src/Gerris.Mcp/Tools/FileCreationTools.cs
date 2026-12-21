using System.Text.Json.Serialization;
using Gerris.Core.Workspaces;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>File creation tool rows (G-247): new files and directories only; an existing path is never overwritten.</summary>
internal static class FileCreationTools
{
    private const string CreateFileArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"path":{"type":"string","minLength":1},"text":{"type":"string"}},"required":["workspaceId","path"],"additionalProperties":false}""";
    private const string CreateDirectoryArguments = """{"type":"object","properties":{"workspaceId":{"type":"string","minLength":1},"path":{"type":"string","minLength":1}},"required":["workspaceId","path"],"additionalProperties":false}""";

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("create_file", CreateFileArguments, McpToolAdapters.Sync(CreateFile), FileCreationToolsJson.Default.FileEntryInfo),
        new("create_directory", CreateDirectoryArguments, McpToolAdapters.Sync(CreateDirectory), FileCreationToolsJson.Default.FileEntryInfo),
    ];

    private static CallToolResult CreateFile(McpToolCall call) =>
        call.WithWorkspace(FileCreationToolsJson.Default.CreateFileArgs, (args, workspace) =>
            McpResults.From(FileEntryInfo.FromResult(workspace.Operations.CreateFile(args.Path, args.Text ?? "")), FileCreationToolsJson.Default.FileEntryInfo));

    private static CallToolResult CreateDirectory(McpToolCall call) =>
        call.WithWorkspace(FileCreationToolsJson.Default.CreateDirectoryArgs, (args, workspace) =>
            McpResults.From(FileEntryInfo.FromResult(workspace.Operations.CreateDirectory(args.Path)), FileCreationToolsJson.Default.FileEntryInfo));
}

/// <summary>Arguments of <c>create_file</c>: a new file at <c>path</c> with optional initial <c>text</c>.</summary>
internal sealed record CreateFileArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
    public required string Path { get; init; }
    public string? Text { get; init; }
}

/// <summary>Arguments of <c>create_directory</c>: a new directory at <c>path</c>.</summary>
internal sealed record CreateDirectoryArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }
    public required string Path { get; init; }
}

/// <summary>Source-generated JSON contract for the file creation tools (NativeAOT-safe; same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CreateFileArgs))]
[JsonSerializable(typeof(CreateDirectoryArgs))]
[JsonSerializable(typeof(FileEntryInfo))]
internal sealed partial class FileCreationToolsJson : JsonSerializerContext;
