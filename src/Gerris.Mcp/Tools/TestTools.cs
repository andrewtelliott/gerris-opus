using System.Text.Json.Serialization;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Tools.Execution;
using Gerris.Tools.Testing;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Test tool rows (G-272): list and start the workspace's test runs and read them, through the shared test and
/// execution services. A run is identified by an id this session issued (<see cref="McpSession.TestRuns"/>).
/// </summary>
internal static class TestTools
{
    /// <summary>Longest a discovery run may take before it is stopped; bounds the call.</summary>
    internal static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromMinutes(2);

    private const string WorkspaceProperty = """"
        "workspaceId":{"type":"string","description":"Id from get_workspace."}
        """";

    private const string ProfileProperty = """"
        "profileId":{"type":"string","description":"Id of a test configuration from list_test_configurations."}
        """";

    private const string RunProperty = """"
        "runId":{"type":"string","description":"Id returned by run_tests, run_test or debug_test."}
        """";

    private const string CursorProperty = """"
        "cursor":{"type":"string","description":"nextCursor of the previous page."}
        """";

    private const string NoBuildProperty = """"
        "noBuild":{"type":"boolean","description":"Run without building first. Default false."}
        """";

    private const string TestNameProperty = """"
        "testName":{"type":"string","minLength":1,"description":"Exact test name as discover_tests lists it."}
        """";

    private static readonly string ListConfigurationsSchema = Schema($"{WorkspaceProperty},{CursorProperty}", "workspaceId");
    private static readonly string DiscoverSchema = Schema($"{WorkspaceProperty},{ProfileProperty},{NoBuildProperty},{CursorProperty}", "workspaceId", "profileId");
    private static readonly string RunTestsSchema = Schema($"{WorkspaceProperty},{ProfileProperty},{NoBuildProperty}", "workspaceId", "profileId");
    private static readonly string RunTestSchema = Schema($"{WorkspaceProperty},{ProfileProperty},{TestNameProperty},{NoBuildProperty}", "workspaceId", "profileId", "testName");
    private static readonly string DebugTestSchema = Schema($"{WorkspaceProperty},{ProfileProperty},{TestNameProperty}", "workspaceId", "profileId", "testName");
    private static readonly string RunSchema = Schema($"{WorkspaceProperty},{RunProperty}", "workspaceId", "runId");
    private static readonly string RunPageSchema = Schema($"{WorkspaceProperty},{RunProperty},{CursorProperty}", "workspaceId", "runId");

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("list_test_configurations", ListConfigurationsSchema, McpToolAdapters.Sync(ListConfigurations)),
        new("discover_tests", DiscoverSchema, (call, cancellationToken) => DiscoverTests(call, cancellationToken)),
        new("run_tests", RunTestsSchema, McpToolAdapters.Sync(RunAll)),
        new("run_test", RunTestSchema, McpToolAdapters.Sync(RunOne)),
        new("debug_test", DebugTestSchema, McpToolAdapters.Sync(DebugOne)),
        new("get_test_status", RunSchema, McpToolAdapters.Sync(GetStatus)),
        new("get_test_results", RunPageSchema, McpToolAdapters.Sync(GetResults)),
        new("get_test_output", RunPageSchema, McpToolAdapters.Sync(GetOutput)),
        new("cancel_test_run", RunSchema, McpToolAdapters.Sync(Cancel)),
    ];

    private static string Schema(string properties, params string[] required) =>
        $$"""{"type":"object","properties":{ {{properties}} },"required":[{{string.Join(',', required.Select(r => $"\"{r}\""))}}],"additionalProperties":false}""";

    private static CallToolResult ListConfigurations(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.ListConfigurationsArgs, (args, workspace) =>
        {
            var discovered = TestProfileDiscovery.Discover(workspace.Root, workspace.Exclusions);
            if (!discovered.IsSuccess)
            {
                return McpResults.Failure(discovered.Error);
            }

            var items = discovered.Value.Profiles.Select(ToConfiguration).ToList();
            var page = McpPaging.Items(items, VersionOf(items.Select(item => item.Id)), args.Cursor, TestToolsJsonContext.Default.TestConfiguration);
            return McpResults.From(page, TestToolsJsonContext.Default.McpPageTestConfiguration);
        });

    private static ValueTask<CallToolResult> DiscoverTests(McpToolCall call, CancellationToken cancellationToken) =>
        call.WithWorkspaceAsync(
            TestToolsJsonContext.Default.DiscoverTestsArgs,
            (args, workspace, token) => DiscoverAsync(call.Session, args, workspace, token),
            cancellationToken);

    private static async ValueTask<CallToolResult> DiscoverAsync(McpSession session, DiscoverTestsArgs args, Workspace workspace, CancellationToken cancellationToken)
    {
        var profile = SelectProfile(workspace, args.ProfileId);
        if (!profile.IsSuccess)
        {
            return McpResults.Failure(profile.Error);
        }

        var service = ExecutionOf(session);
        if (!service.IsSuccess)
        {
            return McpResults.Failure(service.Error);
        }

        var names = await TestRunner.DiscoverAsync(service.Value, profile.Value, args.NoBuild ?? false, DiscoveryTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (!names.IsSuccess)
        {
            return McpResults.Failure(names.Error);
        }

        var page = McpPaging.Items(names.Value, VersionOf(names.Value), args.Cursor, TestToolsJsonContext.Default.String);
        return McpResults.From(page, TestToolsJsonContext.Default.McpPageString);
    }

    private static CallToolResult RunAll(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.RunTestsArgs, (args, workspace) =>
            StartRun(call.Session, workspace, args.ProfileId, filter: null, args.NoBuild ?? false));

    private static CallToolResult RunOne(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.RunTestArgs, (args, workspace) =>
            NonBlank(args.TestName) is { } name
                ? StartRun(call.Session, workspace, args.ProfileId, name, args.NoBuild ?? false)
                : Invalid("testName must not be empty."));

    /// <summary>
    /// Debugging a test needs a .NET debug adapter; none exists in this environment, so the call names the missing
    /// prerequisite instead of starting a run that cannot stop at breakpoints.
    /// </summary>
    private static CallToolResult DebugOne(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.DebugTestArgs, (args, _) =>
            NonBlank(args.TestName) is null
                ? Invalid("testName must not be empty.")
                : McpResults.Failure(new OperationError(
                    ErrorCodes.ProviderUnavailable,
                    "Debugging a test needs a .NET debug adapter, and none is available in this environment.",
                    new Dictionary<string, string> { ["prerequisite"] = "A .NET debug adapter (for example netcoredbg or vsdbg) installed and configured for the engine." })));

    private static CallToolResult GetStatus(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.RunArgs, (args, _) =>
            WithRun(call.Session, args.RunId, run =>
            {
                var snapshot = run.Snapshot();
                return McpResults.Success(
                    new TestRunState(StatusName(snapshot.Status), snapshot.Passed, snapshot.Failed, snapshot.Skipped, snapshot.Partial, snapshot.Error),
                    TestToolsJsonContext.Default.TestRunState);
            }));

    private static CallToolResult GetResults(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.RunPageArgs, (args, _) =>
            WithRun(call.Session, args.RunId, run =>
            {
                var snapshot = run.Snapshot();
                var version = $"{snapshot.Status}:{snapshot.Cases.Count}:{snapshot.Passed}:{snapshot.Failed}:{snapshot.Skipped}";
                var cases = snapshot.Cases.Select(c => new TestCase(c.Name, c.Outcome.ToString().ToLowerInvariant(), c.FailureMessage)).ToList();
                var page = McpPaging.Items(cases, version, args.Cursor, TestToolsJsonContext.Default.TestCase);
                return McpResults.From(page, TestToolsJsonContext.Default.McpPageTestCase);
            }));

    private static CallToolResult GetOutput(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.RunPageArgs, (args, _) =>
            WithRun(call.Session, args.RunId, run =>
            {
                var execution = run.Execution.Snapshot();
                var version = $"{execution.State}:{execution.Output.Text.Length}";
                return McpResults.From(McpPaging.Text(execution.Output.Text, version, args.Cursor), TestToolsJsonContext.Default.McpTextPage);
            }));

    private static CallToolResult Cancel(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.RunArgs, (args, _) =>
            WithRun(call.Session, args.RunId, run =>
            {
                var service = ExecutionOf(call.Session);
                return service.IsSuccess
                    ? McpResults.From(service.Value.Stop(run.Execution.Id))
                    : McpResults.Failure(service.Error);
            }));

    private static CallToolResult StartRun(McpSession session, Workspace workspace, string profileId, string? filter, bool noBuild)
    {
        var profile = SelectProfile(workspace, profileId);
        if (!profile.IsSuccess)
        {
            return McpResults.Failure(profile.Error);
        }

        var service = ExecutionOf(session);
        if (!service.IsSuccess)
        {
            return McpResults.Failure(service.Error);
        }

        // A fresh directory per run keeps each TRX separate; the run is read back from it when it ends.
        var resultsDirectory = Path.Combine(Path.GetTempPath(), "gerris-tests", Path.GetRandomFileName());
        Directory.CreateDirectory(resultsDirectory);
        var run = TestRunner.StartRun(service.Value, profile.Value, resultsDirectory, filter, noBuild);
        if (!run.IsSuccess)
        {
            return McpResults.Failure(run.Error);
        }

        var id = session.TestRuns.Add(session, run.Value);
        if (!id.IsSuccess)
        {
            // The run has no id to read or cancel by, so it is stopped instead of left running unowned.
            _ = service.Value.Stop(run.Value.Execution.Id);
            return McpResults.Failure(id.Error);
        }

        return McpResults.Success(new TestRunStarted(id.Value), TestToolsJsonContext.Default.TestRunStarted);
    }

    private static CallToolResult WithRun(McpSession session, string runId, Func<TestRun, CallToolResult> body)
    {
        var run = session.TestRuns.Find(session, runId);
        return run.IsSuccess ? body(run.Value) : McpResults.Failure(run.Error);
    }

    private static OperationResult<TestRunnerProfile> SelectProfile(Workspace workspace, string profileId)
    {
        var discovered = TestProfileDiscovery.Discover(workspace.Root, workspace.Exclusions);
        return discovered.IsSuccess
            ? TestProfileDiscovery.Select(discovered.Value.Profiles, profileId)
            : OperationResult<TestRunnerProfile>.Failure(discovered.Error!);
    }

    private static OperationResult<ExecutionService> ExecutionOf(McpSession session) =>
        session.Engine.Execution is { } service
            ? OperationResult<ExecutionService>.Success(service)
            : OperationResult<ExecutionService>.Failure(ErrorCodes.InvalidState, "Execution is not available for the open workspace.");

    private static TestConfiguration ToConfiguration(TestRunnerProfile profile) =>
        new(profile.Id, profile.Runner.ToString().ToLowerInvariant(), profile.Manifest, profile.WorkingDirectory);

    private static string StatusName(TestRunStatus status) => status switch
    {
        TestRunStatus.Running => "running",
        TestRunStatus.Completed => "completed",
        TestRunStatus.Failed => "failed",
        TestRunStatus.NoMatch => "no_match",
        _ => "cancelled",
    };

    private static string VersionOf(IEnumerable<string> keys) => string.Join('\n', keys);

    private static string? NonBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static CallToolResult Invalid(string message) =>
        McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));
}

/// <summary>Arguments of <c>list_test_configurations</c>.</summary>
internal sealed class ListConfigurationsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>discover_tests</c>.</summary>
internal sealed class DiscoverTestsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string ProfileId { get; init; }

    public bool? NoBuild { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>run_tests</c>.</summary>
internal sealed class RunTestsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string ProfileId { get; init; }

    public bool? NoBuild { get; init; }
}

/// <summary>Arguments of <c>run_test</c>.</summary>
internal sealed class RunTestArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string ProfileId { get; init; }

    public required string TestName { get; init; }

    public bool? NoBuild { get; init; }
}

/// <summary>Arguments of <c>debug_test</c>.</summary>
internal sealed class DebugTestArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string ProfileId { get; init; }

    public required string TestName { get; init; }
}

/// <summary>Arguments of the calls that name one run: <c>get_test_status</c> and <c>cancel_test_run</c>.</summary>
internal sealed class RunArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string RunId { get; init; }
}

/// <summary>Arguments of the paged reads of one run: <c>get_test_results</c> and <c>get_test_output</c>.</summary>
internal sealed class RunPageArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string RunId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>One test profile as <c>list_test_configurations</c> reports it.</summary>
internal sealed record TestConfiguration(string Id, string Runner, string Manifest, string? WorkingDirectory);

/// <summary>Result of <c>run_tests</c>, <c>run_test</c>: the id that names the started run.</summary>
internal sealed record TestRunStarted(string RunId);

/// <summary>One test case of <c>get_test_results</c>; <c>outcome</c> is passed, failed or skipped.</summary>
internal sealed record TestCase(string Name, string Outcome, string? FailureMessage);

/// <summary>Result of <c>get_test_status</c>: a run read at one point; <c>partial</c> is true while its results are console lines.</summary>
internal sealed record TestRunState(string Status, int Passed, int Failed, int Skipped, bool Partial, string? Error);

/// <summary>The source-generated JSON contract for the test tools (NativeAOT-safe), same options as the other groups.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ListConfigurationsArgs))]
[JsonSerializable(typeof(DiscoverTestsArgs))]
[JsonSerializable(typeof(RunTestsArgs))]
[JsonSerializable(typeof(RunTestArgs))]
[JsonSerializable(typeof(DebugTestArgs))]
[JsonSerializable(typeof(RunArgs))]
[JsonSerializable(typeof(RunPageArgs))]
[JsonSerializable(typeof(TestConfiguration))]
[JsonSerializable(typeof(McpPage<TestConfiguration>))]
[JsonSerializable(typeof(McpPage<string>))]
[JsonSerializable(typeof(TestRunStarted))]
[JsonSerializable(typeof(TestRunState))]
[JsonSerializable(typeof(TestCase))]
[JsonSerializable(typeof(McpPage<TestCase>))]
[JsonSerializable(typeof(McpTextPage))]
internal sealed partial class TestToolsJsonContext : JsonSerializerContext;
