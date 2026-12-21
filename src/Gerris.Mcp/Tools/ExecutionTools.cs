using System.Globalization;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Tools.Execution;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Shared steps of the build and run tools: starting a declared command of one kind, and reading the operations this
/// session started. Handlers only bind arguments and call these.
/// </summary>
internal static class ExecutionTools
{
    /// <summary>
    /// Starts the declared command <paramref name="configurationId"/> when it is of <paramref name="kind"/>, and returns
    /// the session-owned operation id. The command's text never comes from the caller; trust is checked by the service.
    /// </summary>
    public static CallToolResult Start(McpToolCall call, Workspace workspace, string configurationId, ExecutionCommandKind kind)
    {
        var declared = ExecutionConfigurationReader.Load(workspace.Root).Configuration.Commands
            .FirstOrDefault(command => command.Id == configurationId);
        if (declared is null)
        {
            return McpResults.From(OperationResult<OperationStarted>.Failure(ErrorCodes.NotFound, $"No declared command '{configurationId}' in .gerris/execution.json."), ExecutionToolsJsonContext.Default.OperationStarted);
        }

        if (declared.Kind != kind)
        {
            return McpResults.From(OperationResult<OperationStarted>.Failure(ErrorCodes.InvalidArgument, $"'{configurationId}' is not a {KindName(kind)} command."), ExecutionToolsJsonContext.Default.OperationStarted);
        }

        var service = Service(call.Session.Engine);
        if (!service.IsSuccess)
        {
            return McpResults.Failure(service.Error);
        }

        var started = declared.Console == ExecutionConsole.IntegratedTerminal
            ? service.Value.StartDeclaredInTerminal(configurationId, call.Session.Engine.Terminals)
            : service.Value.StartDeclared(configurationId);
        if (!started.IsSuccess)
        {
            return started.Error.Code == ErrorCodes.PermissionDenied
                ? McpResults.Failure(new OperationError(ErrorCodes.PermissionDenied, UntrustedHint))
                : McpResults.Failure(started.Error);
        }

        var owned = call.Session.Runs.Add(call.Session, new OwnedExecution(service.Value, started.Value, KindName(kind), ToolName(kind)));
        if (!owned.IsSuccess)
        {
            // The process must not run without a handle this session can use to see or stop it.
            service.Value.Stop(started.Value.Id);
            return McpResults.Failure(owned.Error);
        }

        return McpResults.Success(new OperationStarted(owned.Value, configurationId), ExecutionToolsJsonContext.Default.OperationStarted);
    }

    /// <summary>The engine's execution service for the current workspace, or <c>invalid_state</c> when none is open.</summary>
    public static OperationResult<ExecutionService> Service(GerrisEngine engine) =>
        engine.Execution is { } service
            ? OperationResult<ExecutionService>.Success(service)
            : OperationResult<ExecutionService>.Failure(ErrorCodes.InvalidState, "No workspace execution service is available; open a workspace first.");

    /// <summary>The run this session started under <paramref name="operationId"/>; unknown and foreign ids are <c>not_found</c>.</summary>
    public static OperationResult<OwnedExecution> Owned(McpToolCall call, string operationId) =>
        call.Session.Runs.Find(call.Session, operationId);

    public static OperationStatus StatusOf(string operationId, ExecutionOperation operation)
    {
        var snapshot = operation.Snapshot();
        return new OperationStatus(
            operationId,
            snapshot.CommandId,
            snapshot.State.ToString(),
            snapshot.ExitCode,
            snapshot.Error?.Message);
    }

    public static string Count(int count) => count.ToString(CultureInfo.InvariantCulture);

    /// <summary>A started run and the service that owns it: stopping goes through that service, even after the workspace changed.</summary>
    internal sealed record OwnedExecution(ExecutionService Service, ExecutionOperation Operation, string Kind, string Tool)
    {
        /// <summary>Stops the run; a finished run is left as it is.</summary>
        public OperationResult<Unit> Stop() => Service.Stop(Operation.Id);
    }

    /// <summary>What the user must do: MCP scopes never grant trust, so only the Gerris app can.</summary>
    internal const string UntrustedHint =
        "This workspace is not trusted for running commands, so nothing was started. Trust the workspace in the Gerris app, then retry. MCP tools cannot grant trust.";

    private static string KindName(ExecutionCommandKind kind) => kind switch
    {
        ExecutionCommandKind.Build => "build",
        ExecutionCommandKind.Run => "run",
        ExecutionCommandKind.Clean => "clean",
        _ => kind.ToString().ToLowerInvariant(),
    };

    /// <summary>The tool that starts a command of <paramref name="kind"/>; the caller must be allowed to call it to cancel the run.</summary>
    private static string ToolName(ExecutionCommandKind kind) => kind switch
    {
        ExecutionCommandKind.Build => "build_project",
        ExecutionCommandKind.Run => "run_project",
        ExecutionCommandKind.Clean => "clean_project",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No tool starts this kind of command."),
    };
}
