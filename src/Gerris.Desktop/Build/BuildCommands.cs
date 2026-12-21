using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.Tools.Execution;

namespace Gerris.Desktop.Build;

/// <summary>
/// The build commands, registered in the engine's registry as real commands (not UI-only), so MCP clients can start and
/// cancel the same build the panel shows. <c>gerris.build.start</c> starts the workspace's first declared build command;
/// <c>gerris.build.cancel</c> stops the newest running one. The process, trust check and output live in
/// <see cref="ExecutionService"/>; these handlers only pick the declared command.
/// </summary>
internal static class BuildCommands
{
    public const string StartId = "gerris.build.start";
    public const string CancelId = "gerris.build.cancel";

    /// <summary>The engine scope a caller needs to start or cancel a build.</summary>
    public const string Scope = "execute";

    public static void Register(GerrisEngine engine)
    {
        engine.Commands.Register(new CommandDescriptor(StartId, "Build: Start", "Build", RequiredScope: Scope), (_, _, _) => StartAsync(engine));
        engine.Commands.Register(new CommandDescriptor(CancelId, "Build: Cancel", "Build", RequiredScope: Scope), (_, _, _) => CancelAsync(engine));
    }

    /// <summary>The ids of the declared commands of kind Build. Reads the workspace configuration, so call off the UI thread.</summary>
    public static HashSet<string> BuildCommandIds(WorkspaceRoot root) =>
        ExecutionConfigurationReader.Load(root).Configuration.Commands
            .Where(command => command.Kind == ExecutionCommandKind.Build)
            .Select(command => command.Id)
            .ToHashSet();

    private static async ValueTask<OperationResult<JsonElement?>> StartAsync(GerrisEngine engine)
    {
        if (engine.Workspaces.Current is not { } workspace || engine.Execution is not { } execution)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "No workspace is open.");
        }

        var root = workspace.Root;
        var build = await Task.Run(() => ExecutionConfigurationReader.Load(root).Configuration.Commands
            .FirstOrDefault(command => command.Kind == ExecutionCommandKind.Build));
        if (build is null)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.NotFound, "No build command is declared in .gerris/execution.json.");
        }

        var started = execution.StartDeclared(build.Id);
        return started.IsSuccess
            ? OperationResult.Success<JsonElement?>(null)
            : OperationResult<JsonElement?>.Failure(started.Error!);
    }

    private static async ValueTask<OperationResult<JsonElement?>> CancelAsync(GerrisEngine engine)
    {
        if (engine.Workspaces.Current is not { } workspace || engine.Execution is not { } execution)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "No workspace is open.");
        }

        var root = workspace.Root;
        var ids = await Task.Run(() => BuildCommandIds(root));
        var running = execution.List().LastOrDefault(operation => ids.Contains(operation.CommandId)
            && operation.Snapshot().State == ExecutionState.Running);
        if (running is null)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.NotFound, "No build is running.");
        }

        var stopped = execution.Stop(running.Id);
        return stopped.IsSuccess
            ? OperationResult.Success<JsonElement?>(null)
            : OperationResult<JsonElement?>.Failure(stopped.Error!);
    }
}
