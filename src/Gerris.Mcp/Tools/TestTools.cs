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

    /// <summary>Most candidate names an ambiguous <c>run_test</c> lists in its error.</summary>
    private const int MaxCandidates = 20;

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
        "testName":{"type":"string","minLength":1,"description":"A test name as discover_tests lists it, or Class.Method. It must name exactly one listed test."}
        """";

    private const string DiscoveryIdProperty = """"
        "discoveryId":{"type":"string","description":"discoveryId of an earlier discover_tests call. With cursor, pages that listing without discovering again; profileId is then not needed."}
        """";

    private static readonly string ListConfigurationsSchema = Schema($"{WorkspaceProperty},{CursorProperty}", "workspaceId");
    private static readonly string DiscoverSchema = Schema($"{WorkspaceProperty},{ProfileProperty},{NoBuildProperty},{DiscoveryIdProperty},{CursorProperty}", "workspaceId");
    private static readonly string RunTestsSchema = Schema($"{WorkspaceProperty},{ProfileProperty},{NoBuildProperty}", "workspaceId", "profileId");
    private static readonly string RunTestSchema = Schema($"{WorkspaceProperty},{ProfileProperty},{TestNameProperty},{NoBuildProperty}", "workspaceId", "profileId", "testName");
    private static readonly string DebugTestSchema = Schema($"{WorkspaceProperty},{ProfileProperty},{TestNameProperty}", "workspaceId", "profileId", "testName");
    private static readonly string RunSchema = Schema($"{WorkspaceProperty},{RunProperty}", "workspaceId", "runId");
    private static readonly string RunPageSchema = Schema($"{WorkspaceProperty},{RunProperty},{CursorProperty}", "workspaceId", "runId");

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("list_test_configurations", ListConfigurationsSchema, McpToolAdapters.Sync(ListConfigurations), TestToolsJsonContext.Default.McpPageTestConfiguration),
        new("discover_tests", DiscoverSchema, (call, cancellationToken) => DiscoverTests(call, cancellationToken), TestToolsJsonContext.Default.TestDiscoveryPage),
        new("run_tests", RunTestsSchema, McpToolAdapters.Sync(RunAll), TestToolsJsonContext.Default.TestRunStarted),
        new("run_test", RunTestSchema, (call, cancellationToken) => RunOne(call, cancellationToken), TestToolsJsonContext.Default.TestRunStarted),
        new("debug_test", DebugTestSchema, McpToolAdapters.Sync(DebugOne), TestToolsJsonContext.Default.TestRunStarted),
        new("get_test_status", RunSchema, McpToolAdapters.Sync(GetStatus), TestToolsJsonContext.Default.TestRunState),
        new("get_test_results", RunPageSchema, McpToolAdapters.Sync(GetResults), TestToolsJsonContext.Default.McpPageTestCase),
        new("get_test_output", RunPageSchema, McpToolAdapters.Sync(GetOutput), TestToolsJsonContext.Default.McpTextPage),
        new("cancel_test_run", RunSchema, McpToolAdapters.Sync(Cancel), McpJsonContext.Default.Unit),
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

    /// <summary>
    /// Lists the workspace's tests. A discovery is stored in the session and returned with its <c>discoveryId</c>; pages
    /// of it are read back from that store, so no later call starts another discovery process.
    /// </summary>
    private static async ValueTask<CallToolResult> DiscoverAsync(McpSession session, DiscoverTestsArgs args, Workspace workspace, CancellationToken cancellationToken)
    {
        if (args.DiscoveryId is { } discoveryId)
        {
            var listed = session.Discoveries.Find(session, discoveryId);
            return listed.IsSuccess ? PageDiscovery(discoveryId, listed.Value, args.Cursor) : McpResults.Failure(listed.Error);
        }

        if (args.Cursor is not null)
        {
            return Invalid("cursor pages a listing: pass the discoveryId it came with.");
        }

        if (NonBlank(args.ProfileId) is not { } profileId)
        {
            return Invalid("profileId must not be empty.");
        }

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

        var names = await TestRunner.DiscoverAsync(service.Value, profile.Value, args.NoBuild ?? false, DiscoveryTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (!names.IsSuccess)
        {
            return McpResults.Failure(names.Error);
        }

        var id = session.Discoveries.Add(session, names.Value);
        return id.IsSuccess ? PageDiscovery(id.Value, names.Value, cursor: null) : McpResults.Failure(id.Error);
    }

    private static CallToolResult PageDiscovery(string discoveryId, IReadOnlyList<string> listed, string? cursor)
    {
        var page = McpPaging.Items(listed, discoveryId, cursor, TestToolsJsonContext.Default.String);
        return page.IsSuccess
            ? McpResults.Success(new TestDiscoveryPage(discoveryId, page.Value.Items, page.Value.NextCursor), TestToolsJsonContext.Default.TestDiscoveryPage)
            : McpResults.Failure(page.Error);
    }

    private static CallToolResult RunAll(McpToolCall call) =>
        call.WithWorkspace(TestToolsJsonContext.Default.RunTestsArgs, (args, workspace) =>
            StartRun(call.Session, workspace, args.ProfileId, filter: null, args.NoBuild ?? false, "run_tests"));

    private static ValueTask<CallToolResult> RunOne(McpToolCall call, CancellationToken cancellationToken) =>
        call.WithWorkspaceAsync(
            TestToolsJsonContext.Default.RunTestArgs,
            (args, workspace, token) => RunOneAsync(call.Session, args, workspace, token),
            cancellationToken);

    /// <summary>
    /// Resolves <c>testName</c> against a fresh listing before starting anything: a name that matches no test, or more
    /// than one, starts no run.
    /// </summary>
    private static async ValueTask<CallToolResult> RunOneAsync(McpSession session, RunTestArgs args, Workspace workspace, CancellationToken cancellationToken)
    {
        if (NonBlank(args.TestName) is not { } name)
        {
            return Invalid("testName must not be empty.");
        }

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

        var listed = await TestRunner.DiscoverAsync(service.Value, profile.Value, args.NoBuild ?? false, DiscoveryTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (!listed.IsSuccess)
        {
            return McpResults.Failure(listed.Error);
        }

        var match = ResolveTest(listed.Value, name);
        return match.IsSuccess
            ? StartTestRun(session, service.Value, profile.Value, match.Value.Name, match.Value.FullyQualified, args.NoBuild ?? false, "run_test")
            : McpResults.Failure(match.Error);
    }

    /// <summary>
    /// The filter that runs the test <paramref name="name"/> names. A listed name is matched exactly. A dotted name the
    /// listing does not carry (<c>Class.Method</c>: discovery lists display names without their class) is matched as a
    /// substring of the fully qualified name.
    /// </summary>
    /// <returns>
    /// <c>invalid_argument</c> listing up to <see cref="MaxCandidates"/> names when a listed name is shared by more than one
    /// test; <c>not_found</c> when neither a listed name nor a dotted name can match.
    /// </returns>
    private static OperationResult<TestSelection> ResolveTest(IReadOnlyList<string> listed, string name)
    {
        var matches = listed.Where(l => l == name).ToList();
        if (matches.Count > 1)
        {
            var more = matches.Count > MaxCandidates ? $" and {matches.Count - MaxCandidates} more" : string.Empty;
            return OperationResult<TestSelection>.Failure(
                ErrorCodes.InvalidArgument,
                $"testName {name} matches {matches.Count} tests ({string.Join(", ", matches.Take(MaxCandidates))}{more}); name one with its Class.Method.");
        }

        if (matches.Count == 1)
        {
            return OperationResult.Success(new TestSelection(name, FullyQualified: false));
        }

        return name.Contains('.', StringComparison.Ordinal)
            ? OperationResult.Success(new TestSelection(name, FullyQualified: true))
            : OperationResult<TestSelection>.Failure(ErrorCodes.NotFound, $"No test named {name} is listed by discover_tests.");
    }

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

    private static CallToolResult StartRun(McpSession session, Workspace workspace, string profileId, string? filter, bool noBuild, string tool)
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

        return StartTestRun(session, service.Value, profile.Value, filter, fullyQualified: false, noBuild, tool);
    }

    /// <summary>Starts a run in a fresh results directory, which the run owns until it leaves the session (<see cref="OwnedTestRun"/>).</summary>
    private static CallToolResult StartTestRun(McpSession session, ExecutionService service, TestRunnerProfile profile, string? filter, bool fullyQualified, bool noBuild, string tool)
    {
        // A fresh directory per run keeps each TRX separate; the run is read back from it when it ends.
        var resultsDirectory = Path.Combine(Path.GetTempPath(), "gerris-tests", Path.GetRandomFileName());
        Directory.CreateDirectory(resultsDirectory);
        var run = TestRunner.StartRun(service, profile, resultsDirectory, filter, noBuild, fullyQualified);
        if (!run.IsSuccess)
        {
            Directory.Delete(resultsDirectory, recursive: true);
            return McpResults.Failure(run.Error);
        }

        var owned = new OwnedTestRun(run.Value, service, resultsDirectory, tool);
        var id = session.TestRuns.Add(session, owned);
        if (!id.IsSuccess)
        {
            // The run has no id to read or cancel by, so it is stopped and its directory released instead of left behind.
            owned.Release();
            return McpResults.Failure(id.Error);
        }

        return McpResults.Success(new TestRunStarted(id.Value), TestToolsJsonContext.Default.TestRunStarted);
    }

    private static CallToolResult WithRun(McpSession session, string runId, Func<TestRun, CallToolResult> body)
    {
        var run = session.TestRuns.Find(session, runId);
        return run.IsSuccess ? body(run.Value.Run) : McpResults.Failure(run.Error);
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

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static CallToolResult Invalid(string message) =>
        McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));
}

/// <summary>Arguments of <c>list_test_configurations</c>.</summary>
internal sealed class ListConfigurationsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? Cursor { get; init; }
}

/// <summary>Arguments of <c>discover_tests</c>: <c>profileId</c> starts a discovery; <c>discoveryId</c> pages a stored one.</summary>
internal sealed class DiscoverTestsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public string? ProfileId { get; init; }

    public string? DiscoveryId { get; init; }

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

/// <summary>One page of <c>discover_tests</c>: <c>discoveryId</c> names the stored listing the page belongs to; pass it with <c>nextCursor</c>.</summary>
internal sealed record TestDiscoveryPage(string DiscoveryId, IReadOnlyList<string> Items, string? NextCursor);

/// <summary>One test case of <c>get_test_results</c>; <c>outcome</c> is passed, failed or skipped.</summary>
internal sealed record TestCase(string Name, string Outcome, string? FailureMessage);

/// <summary>A test name resolved against the listing: the filter text and whether it matches the fully qualified name.</summary>
internal sealed record TestSelection(string Name, bool FullyQualified);

/// <summary>Result of <c>get_test_status</c>: a run read at one point; <c>partial</c> is true while its results are console lines.</summary>
internal sealed record TestRunState(string Status, int Passed, int Failed, int Skipped, bool Partial, string? Error);

/// <summary>
/// A started test run and the temporary directory its TRX is written to. The session's registry releases it when the run
/// leaves the registry or the session ends.
/// </summary>
internal sealed class OwnedTestRun(TestRun run, ExecutionService service, string resultsDirectory, string tool)
{
    /// <summary>The run itself.</summary>
    public TestRun Run { get; } = run;

    /// <summary>The directory holding this run's TRX; removed by <see cref="Release"/>.</summary>
    public string ResultsDirectory { get; } = resultsDirectory;

    /// <summary>The tool that started the run (<c>run_tests</c> or <c>run_test</c>).</summary>
    public string Tool { get; } = tool;

    /// <summary>Requests the run to stop; a finished run is left as it is.</summary>
    public OperationResult<Unit> Stop() => service.Stop(Run.Execution.Id);

    /// <summary>
    /// Stops the run if it is still going, then removes its results directory once the runner has exited (at once when it
    /// already has).
    /// </summary>
    public void Release()
    {
        if (!Run.IsFinished)
        {
            _ = service.Stop(Run.Execution.Id);
        }

        var completion = Run.Execution.Completion;
        if (completion.IsCompleted)
        {
            Delete();
        }
        else
        {
            _ = completion.ContinueWith(_ => Delete(), TaskScheduler.Default);
        }
    }

    private void Delete()
    {
        if (Directory.Exists(ResultsDirectory))
        {
            Directory.Delete(ResultsDirectory, recursive: true);
        }
    }
}

/// <summary>The source-generated JSON contract for the test tools (NativeAOT-safe), same options as the other groups.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ListConfigurationsArgs))]
[JsonSerializable(typeof(DiscoverTestsArgs))]
[JsonSerializable(typeof(RunTestsArgs))]
[JsonSerializable(typeof(RunTestArgs))]
[JsonSerializable(typeof(DebugTestArgs))]
[JsonSerializable(typeof(RunArgs))]
[JsonSerializable(typeof(RunPageArgs))]
[JsonSerializable(typeof(TestConfiguration))]
[JsonSerializable(typeof(McpPage<TestConfiguration>))]
[JsonSerializable(typeof(TestDiscoveryPage))]
[JsonSerializable(typeof(TestRunStarted))]
[JsonSerializable(typeof(TestRunState))]
[JsonSerializable(typeof(TestCase))]
[JsonSerializable(typeof(McpPage<TestCase>))]
[JsonSerializable(typeof(McpTextPage))]
internal sealed partial class TestToolsJsonContext : JsonSerializerContext;
