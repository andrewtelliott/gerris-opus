using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Tools.Execution;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Run and process tool rows (G-271). A run starts only a command the workspace declares as <c>run</c>, through the
/// shared <see cref="ExecutionService"/>; trust is checked there. Operation ids are mapped to ids owned by the calling
/// session, so one session cannot read or stop another session's process.
/// </summary>
internal static class RunTools
{
    private const string StartSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "configurationId":{"type":"string","description":"Id from list_run_configurations."}
        },"required":["workspaceId","configurationId"],"additionalProperties":false}
        """;

    private const string OperationSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "processId":{"type":"string","description":"Id returned by run_project."}
        },"required":["workspaceId","processId"],"additionalProperties":false}
        """;

    private const string OutputSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "processId":{"type":"string","description":"Id returned by run_project."},
          "cursor":{"type":"string","description":"Cursor from a previous page of get_process_output; omit for the first page."}
        },"required":["workspaceId","processId"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("run_project", StartSchema, McpToolAdapters.Sync(RunProject), ExecutionToolsJsonContext.Default.OperationStarted),
        new("stop_process", OperationSchema, McpToolAdapters.Sync(StopProcess), McpJsonContext.Default.Unit),
        new("get_process_status", OperationSchema, McpToolAdapters.Sync(GetProcessStatus), ExecutionToolsJsonContext.Default.OperationStatus),
        new("get_process_output", OutputSchema, McpToolAdapters.Sync(GetProcessOutput), ExecutionToolsJsonContext.Default.McpTextPage),
    ];

    private static CallToolResult RunProject(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.StartConfigurationArgs, (args, workspace) =>
            ExecutionTools.Start(call, workspace, args.ConfigurationId, ExecutionCommandKind.Run));

    private static CallToolResult StopProcess(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.OperationArgs, (args, _) =>
        {
            var found = ExecutionTools.Owned(call, args.OperationId);
            if (!found.IsSuccess)
            {
                return McpResults.Failure(found.Error);
            }

            return McpResults.From(found.Value.Stop());
        });

    private static CallToolResult GetProcessStatus(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.OperationArgs, (args, _) =>
        {
            var found = ExecutionTools.Owned(call, args.OperationId);
            return found.IsSuccess
                ? McpResults.Success(ExecutionTools.StatusOf(args.OperationId, found.Value.Operation), ExecutionToolsJsonContext.Default.OperationStatus)
                : McpResults.Failure(found.Error);
        });

    private static CallToolResult GetProcessOutput(McpToolCall call) =>
        call.WithWorkspace(ExecutionToolsJsonContext.Default.OperationPageArgs, (args, _) =>
        {
            var found = ExecutionTools.Owned(call, args.OperationId);
            if (!found.IsSuccess)
            {
                return McpResults.Failure(found.Error);
            }

            var output = found.Value.Operation.Snapshot().Output;
            var page = McpPaging.Text(output.Text, output.TotalBytesWritten.ToString(System.Globalization.CultureInfo.InvariantCulture), args.Cursor);
            return McpResults.From(page, ExecutionToolsJsonContext.Default.McpTextPage);
        });
}
