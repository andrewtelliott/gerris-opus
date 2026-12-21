using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Tools.Execution;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Build tool rows (G-270). Build and clean start only commands the workspace declares as <c>build</c> or <c>clean</c>,
/// through the shared <see cref="ExecutionService"/>, which checks trust. Diagnostics come from parsing the operation's
/// own output, so they are the diagnostics of the real build.
/// </summary>
internal static class BuildTools
{
    private const string ListSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "cursor":{"type":"string","description":"Cursor from a previous page of list_build_configurations; omit for the first page."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string StartSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "configurationId":{"type":"string","description":"Id from list_build_configurations."}
        },"required":["workspaceId","configurationId"],"additionalProperties":false}
        """;

    private const string OperationSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "operationId":{"type":"string","description":"Id returned by build_project or clean_project."}
        },"required":["workspaceId","operationId"],"additionalProperties":false}
        """;

    private const string DiagnosticsSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "operationId":{"type":"string","description":"Id returned by build_project or clean_project."},
          "cursor":{"type":"string","description":"Cursor from a previous page of get_build_diagnostics; omit for the first page."}
        },"required":["workspaceId","operationId"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("list_build_configurations", ListSchema, McpToolAdapters.Sync(ListBuildConfigurations), ExecutionToolsJsonContext.Default.McpPageBuildConfigurationEntry),
        new("build_project", StartSchema, McpToolAdapters.Sync(BuildProject), ExecutionToolsJsonContext.Default.OperationStarted),
        new("clean_project", StartSchema, McpToolAdapters.Sync(CleanProject), ExecutionToolsJsonContext.Default.OperationStarted),
        new("get_build_status", OperationSchema, McpToolAdapters.Sync(GetBuildStatus), ExecutionToolsJsonContext.Default.OperationStatus),
        new("get_build_diagnostics", DiagnosticsSchema, McpToolAdapters.Sync(GetBuildDiagnostics), ExecutionToolsJsonContext.Default.McpPageBuildDiagnostic),
        new("cancel_build", OperationSchema, McpToolAdapters.Sync(CancelBuild), McpJsonContext.Default.Unit),
    ];

    private static CallToolResult ListBuildConfigurations(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.ListBuildConfigurationsArgs, ListBuildPage);

    private static CallToolResult BuildProject(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.StartConfigurationArgs, (args, workspace) =>
            ExecutionTools.Start(call, workspace, args.ConfigurationId, ExecutionCommandKind.Build));

    private static CallToolResult CleanProject(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.StartConfigurationArgs, (args, workspace) =>
            ExecutionTools.Start(call, workspace, args.ConfigurationId, ExecutionCommandKind.Clean));

    private static CallToolResult GetBuildStatus(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.OperationArgs, (args, _) =>
        {
            var found = ExecutionTools.Owned(call, args.OperationId);
            return found.IsSuccess
                ? McpResults.Success(ExecutionTools.StatusOf(args.OperationId, found.Value.Operation), ExecutionToolsJsonContext.Default.OperationStatus)
                : McpResults.Failure(found.Error);
        });

    private static CallToolResult GetBuildDiagnostics(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.OperationPageArgs, (args, _) =>
        {
            var found = ExecutionTools.Owned(call, args.OperationId);
            if (!found.IsSuccess)
            {
                return McpResults.Failure(found.Error);
            }

            var diagnostics = BuildOutputParser.Parse(found.Value.Operation.Snapshot().Output.Text);
            var page = McpPaging.Items(diagnostics, ExecutionTools.Count(diagnostics.Count), args.Cursor, ExecutionToolsJsonContext.Default.BuildDiagnostic);
            return page.IsSuccess
                ? McpResults.Success(page.Value, ExecutionToolsJsonContext.Default.McpPageBuildDiagnostic)
                : McpResults.Failure(page.Error);
        });

    private static CallToolResult CancelBuild(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.OperationArgs, (args, _) =>
        {
            var found = ExecutionTools.Owned(call, args.OperationId);
            if (!found.IsSuccess)
            {
                return McpResults.Failure(found.Error);
            }

            return McpResults.From(found.Value.Stop());
        });

    private static CallToolResult ListBuildPage(ListBuildConfigurationsArgs args, Workspace workspace)
    {
        var builds = ExecutionConfigurationReader.Load(workspace.Root).Configuration.Commands
            .Where(command => command.Kind == ExecutionCommandKind.Build)
            .Select(command => new BuildConfigurationEntry(command.Id, command.Description))
            .ToList();
        var page = McpPaging.Items(builds, ExecutionTools.Count(builds.Count), args.Cursor, ExecutionToolsJsonContext.Default.BuildConfigurationEntry);
        return page.IsSuccess
            ? McpResults.Success(page.Value, ExecutionToolsJsonContext.Default.McpPageBuildConfigurationEntry)
            : McpResults.Failure(page.Error);
    }
}
