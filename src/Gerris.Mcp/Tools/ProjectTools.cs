using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Tools.Execution;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Project, run-configuration and startup-project tool rows (G-280). Discovery and the startup project come from the
/// shared execution services; run configurations are the declared <c>run</c> commands of the workspace's execution file.
/// A run configuration id names a declared command only: no command text can reach a process through it.
/// </summary>
internal static class ProjectTools
{
    private const string ListProjectsSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "cursor":{"type":"string","description":"Cursor from a previous page of list_projects; omit for the first page."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string ListRunConfigurationsSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "cursor":{"type":"string","description":"Cursor from a previous page of list_run_configurations; omit for the first page."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string SelectStartupProjectSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Path of a discovered project file, relative to the workspace root. Solutions are refused."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("list_projects", ListProjectsSchema, McpToolAdapters.Sync(ListProjects), ProjectToolsJsonContext.Default.ProjectListResult),
        new("list_run_configurations", ListRunConfigurationsSchema, McpToolAdapters.Sync(ListRunConfigurations), ProjectToolsJsonContext.Default.McpPageRunConfigurationEntry),
        new("select_startup_project", SelectStartupProjectSchema, McpToolAdapters.Sync(SelectStartupProject), McpJsonContext.Default.Unit),
    ];

    private static CallToolResult ListProjects(McpToolCall call) =>
        call.WithWorkspace(ProjectToolsJsonContext.Default.ListProjectsArgs, (args, workspace) => ListProjectsPage(call.Session.Engine, args, workspace));

    private static CallToolResult ListRunConfigurations(McpToolCall call) =>
        call.WithWorkspace(ProjectToolsJsonContext.Default.ListRunConfigurationsArgs, ListRunConfigurationsPage);

    private static CallToolResult SelectStartupProject(McpToolCall call) =>
        call.WithWorkspace(ProjectToolsJsonContext.Default.SelectStartupProjectArgs, (args, workspace) => SelectStartup(call.Session.Engine, args, workspace));

    private static CallToolResult ListProjectsPage(GerrisEngine engine, ListProjectsArgs args, Workspace workspace)
    {
        var discovered = ProjectDiscovery.Discover(workspace.Root, workspace.Exclusions);
        if (!discovered.IsSuccess)
        {
            return McpResults.Failure(discovered.Error);
        }

        var entries = discovered.Value.Projects
            .Select(project => new ProjectEntry(project.Path.Value, KindName(project.Kind)))
            .ToList();
        var page = McpPaging.Items(entries, entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), args.Cursor, ProjectToolsJsonContext.Default.ProjectEntry);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        var startup = StartupProject(engine, workspace);
        if (!startup.IsSuccess)
        {
            return McpResults.Failure(startup.Error);
        }

        return McpResults.Success(
            new ProjectListResult(startup.Value, discovered.Value.Truncated, page.Value),
            ProjectToolsJsonContext.Default.ProjectListResult);
    }

    private static CallToolResult ListRunConfigurationsPage(ListRunConfigurationsArgs args, Workspace workspace)
    {
        // Only valid declared run commands: an invalid entry in the execution file is never offered.
        var runs = ExecutionConfigurationReader.Load(workspace.Root).Configuration.Commands
            .Where(command => command.Kind == ExecutionCommandKind.Run)
            .Select(command => new RunConfigurationEntry(command.Id, command.Description))
            .ToList();
        var page = McpPaging.Items(runs, runs.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), args.Cursor, ProjectToolsJsonContext.Default.RunConfigurationEntry);
        return page.IsSuccess
            ? McpResults.Success(page.Value, ProjectToolsJsonContext.Default.McpPageRunConfigurationEntry)
            : McpResults.Failure(page.Error);
    }

    private static CallToolResult SelectStartup(GerrisEngine engine, SelectStartupProjectArgs args, Workspace workspace)
    {
        if (engine.StartupProjects is not { } store)
        {
            return McpResults.From(OperationResult<Unit>.Failure(ErrorCodes.InvalidState, "Startup project selection needs a data directory."));
        }

        return McpResults.From(store.Select(workspace.Root, args.Path));
    }

    /// <summary>The selected startup project's path, or null when none is selected or no data directory exists.</summary>
    private static OperationResult<string?> StartupProject(GerrisEngine engine, Workspace workspace)
    {
        if (engine.StartupProjects is not { } store)
        {
            return OperationResult<string?>.Success(null);
        }

        var status = store.Get(workspace.Root);
        return status.IsSuccess
            ? OperationResult<string?>.Success(status.Value.Project?.Value)
            : OperationResult<string?>.Failure(status.Error);
    }

    private static string KindName(ProjectKind kind) => kind switch
    {
        ProjectKind.Solution => "solution",
        ProjectKind.DotNetProject => "project",
        ProjectKind.NodePackage => "node",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown project kind."),
    };
}
