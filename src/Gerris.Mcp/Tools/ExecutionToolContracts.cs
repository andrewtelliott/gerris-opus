using System.Text.Json.Serialization;
using Gerris.Tools.Execution;

namespace Gerris.Mcp;

/// <summary>Arguments of <c>list_build_configurations</c>: the workspace and an optional cursor.</summary>
internal sealed class ListBuildConfigurationsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Cursor from a previous page of the same listing; null for the first page.</summary>
    public string? Cursor { get; init; }
}

/// <summary>Arguments that name a declared command (a build, clean or run configuration) to start.</summary>
internal sealed class StartConfigurationArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Id of a command declared in <c>.gerris/execution.json</c> of the kind the tool starts.</summary>
    public required string ConfigurationId { get; init; }
}

/// <summary>Arguments that name one operation started by this session (build or run).</summary>
internal sealed class OperationArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Operation id returned by <c>build_project</c>, <c>clean_project</c> or <c>run_project</c>.</summary>
    public required string OperationId { get; init; }
}

/// <summary>Arguments of a paged read of one operation: its output or its diagnostics.</summary>
internal sealed class OperationPageArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string OperationId { get; init; }

    /// <summary>Cursor from a previous page of the same read; null for the first page.</summary>
    public string? Cursor { get; init; }
}

/// <summary>One declared build or clean command.</summary>
internal sealed record BuildConfigurationEntry(string Id, string? Description);

/// <summary>Result of starting an operation: its session-owned id.</summary>
internal sealed record OperationStarted(string OperationId, string ConfigurationId);

/// <summary>One operation's state as this session sees it.</summary>
internal sealed record OperationStatus(string OperationId, string ConfigurationId, string State, int? ExitCode, string? Error);

/// <summary>The source-generated JSON contract of the build and run tools. Same options as <see cref="McpJsonContext"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ListBuildConfigurationsArgs))]
[JsonSerializable(typeof(StartConfigurationArgs))]
[JsonSerializable(typeof(OperationArgs))]
[JsonSerializable(typeof(OperationPageArgs))]
[JsonSerializable(typeof(BuildConfigurationEntry))]
[JsonSerializable(typeof(McpPage<BuildConfigurationEntry>))]
[JsonSerializable(typeof(OperationStarted))]
[JsonSerializable(typeof(OperationStatus))]
[JsonSerializable(typeof(BuildDiagnostic))]
[JsonSerializable(typeof(McpPage<BuildDiagnostic>))]
[JsonSerializable(typeof(McpTextPage))]
internal sealed partial class ExecutionToolsJsonContext : JsonSerializerContext;
