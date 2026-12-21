using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.Tools.Testing;

namespace Gerris.Desktop.Testing;

/// <summary>
/// The test commands, registered as real engine commands so MCP clients see the same runs the panel shows.
/// <c>gerris.test.run</c> starts a run through <see cref="TestRunService"/> (optional <c>profile</c> argument, otherwise
/// the first discovered profile) and returns its <c>runId</c>; <c>gerris.test.cancel</c> stops the running runs.
/// </summary>
internal static class TestCommands
{
    public const string RunId = "gerris.test.run";
    public const string CancelId = "gerris.test.cancel";

    /// <summary>The engine scope a caller needs to start or cancel a test run.</summary>
    public const string Scope = "execute";

    public static void Register(GerrisEngine engine)
    {
        engine.Commands.Register(new CommandDescriptor(RunId, "Test: Run", "Test", RequiredScope: Scope), (_, arguments, _) => RunAsync(engine, arguments));
        engine.Commands.Register(new CommandDescriptor(CancelId, "Test: Cancel", "Test", RequiredScope: Scope), (_, _, _) => ValueTask.FromResult(CancelAsync(engine)));
    }

    private static async ValueTask<OperationResult<JsonElement?>> RunAsync(GerrisEngine engine, JsonElement? arguments)
    {
        if (engine.Workspaces.Current is not { } workspace || engine.TestRuns is not { } runs)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "No workspace is open.");
        }

        var requested = arguments is { ValueKind: JsonValueKind.Object } args
            && args.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.String
            ? profile.GetString()
            : null;
        var root = workspace.Root;
        var exclusions = workspace.Exclusions;
        var profileId = requested ?? await Task.Run(() => FirstProfileId(root, exclusions));
        if (profileId is null)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.NotFound, "No test project was found in this workspace.");
        }

        var started = await Task.Run(() => runs.Start(root, exclusions, profileId, filter: null, fullyQualified: false, noBuild: false));
        if (!started.IsSuccess)
        {
            return OperationResult<JsonElement?>.Failure(started.Error!);
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("runId", started.Value.Run.Execution.Id);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return OperationResult.Success<JsonElement?>(document.RootElement.Clone());
    }

    private static string? FirstProfileId(WorkspaceRoot root, IgnoreRules exclusions) =>
        TestProfileDiscovery.Discover(root, exclusions) is { IsSuccess: true, Value: var found }
            ? found.Profiles.FirstOrDefault()?.Id
            : null;

    private static OperationResult<JsonElement?> CancelAsync(GerrisEngine engine)
    {
        if (engine.TestRuns is not { } runs || engine.Execution is not { } execution)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "No workspace is open.");
        }

        var running = runs.List().Where(run => !run.IsFinished).ToList();
        if (running.Count == 0)
        {
            return OperationResult<JsonElement?>.Failure(ErrorCodes.NotFound, "No test run is running.");
        }

        foreach (var run in running)
        {
            execution.Stop(run.Execution.Id);
        }

        return OperationResult.Success<JsonElement?>(null);
    }
}
