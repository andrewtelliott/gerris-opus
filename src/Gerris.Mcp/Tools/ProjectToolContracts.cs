using System.Text.Json.Serialization;
using Gerris.Core.Workspaces;

namespace Gerris.Mcp;

/// <summary>Arguments of <c>list_projects</c>: the workspace and an optional cursor from a previous page.</summary>
internal sealed class ListProjectsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Cursor from a previous page of the same listing; null for the first page.</summary>
    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>list_run_configurations</c>: the workspace and an optional cursor.</summary>
internal sealed class ListRunConfigurationsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Cursor from a previous page of the same listing; null for the first page.</summary>
    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>select_startup_project</c>: a workspace-relative project path.</summary>
internal sealed class SelectStartupProjectArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }
}

/// <summary>One discovered project: its workspace-relative path and kind (<c>solution</c>, <c>project</c> or <c>node</c>).</summary>
internal sealed record ProjectEntry(string Path, string Kind);

/// <summary>
/// Result of <c>list_projects</c>: the startup project (null when none is selected) and one page of the discovered
/// projects. <see cref="Truncated"/> is true when the discovery limit cut the list before every project was found.
/// </summary>
internal sealed record ProjectListResult(string? StartupProject, bool Truncated, McpPage<ProjectEntry> Projects);

/// <summary>One declared run configuration. Its id is the only thing a caller passes to <c>run_project</c>.</summary>
internal sealed record RunConfigurationEntry(string Id, string? Description);

/// <summary>
/// The source-generated JSON contract of the project, build-configuration and run-configuration tools. Same options as
/// <see cref="McpJsonContext"/>: an argument the schema does not name is an <c>invalid_argument</c>.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ListProjectsArgs))]
[JsonSerializable(typeof(ListRunConfigurationsArgs))]
[JsonSerializable(typeof(SelectStartupProjectArgs))]
[JsonSerializable(typeof(ProjectEntry))]
[JsonSerializable(typeof(ProjectListResult))]
[JsonSerializable(typeof(McpPage<ProjectEntry>))]
[JsonSerializable(typeof(RunConfigurationEntry))]
[JsonSerializable(typeof(McpPage<RunConfigurationEntry>))]
internal sealed partial class ProjectToolsJsonContext : JsonSerializerContext;
