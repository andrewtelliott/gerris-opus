using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Gerris.Mcp.Tests.McpDocumentTestKit;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-272: the test tools drive a real MSTest fixture through the official MCP client. A run is started, read and
/// cancelled by the id its session issued; the scope of each tool follows its profile.
/// </summary>
[TestClass]
public sealed class McpTestToolsTests
{
    private const string Manifest = "Fixture.Tests.csproj";
    private const string Profile = "mstest:" + Manifest;
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="MSTest" Version="4.5.3" />
            <Using Include="Microsoft.VisualStudio.TestTools.UnitTesting" />
          </ItemGroup>
        </Project>
        """;

    private const string Source = """
        [TestClass]
        public sealed class FixtureTests
        {
            [TestMethod]
            public void Passes() => Assert.AreEqual(2, 1 + 1);

            [TestMethod]
            public void Fails() => Assert.AreEqual(1, 2);
        }

        [TestClass]
        public sealed class OtherTests
        {
            [TestMethod]
            public void Passes() => Assert.AreEqual(3, 1 + 2);
        }
        """;

    [TestMethod]
    public async Task ListTestConfigurations_FixtureProject_ListsItsMstestProfile()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: false);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("list_test_configurations", Args(await WorkspaceIdAsync(client, cts.Token)), cancellationToken: cts.Token);

        var items = Structured(result).GetProperty("items");
        Assert.AreEqual(1, items.GetArrayLength());
        Assert.AreEqual(Profile, items[0].GetProperty("id").GetString());
        Assert.AreEqual("mstest", items[0].GetProperty("runner").GetString());
    }

    [TestMethod]
    public async Task RunTest_UnknownProfile_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync(
            "run_test",
            Args(await WorkspaceIdAsync(client, cts.Token), ("profileId", "mstest:Missing.csproj"), ("testName", "Passes")),
            cancellationToken: cts.Token);

        Assert.AreEqual("not_found", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task RunTest_EmptyTestName_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync(
            "run_test",
            Args(await WorkspaceIdAsync(client, cts.Token), ("profileId", Profile), ("testName", "  ")),
            cancellationToken: cts.Token);

        Assert.AreEqual("invalid_argument", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task DebugTest_NoDebugAdapter_ReturnsProviderUnavailable()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Debug);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync(
            "debug_test",
            Args(await WorkspaceIdAsync(client, cts.Token), ("profileId", Profile), ("testName", "Passes")),
            cancellationToken: cts.Token);

        Assert.AreEqual("provider_unavailable", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetTestStatus_RunOfAnotherSession_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var owner = SessionOf(engine, temp, McpProfile.Programmer);
        await using var ownerClient = await McpTestHost.ConnectAsync(owner, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(ownerClient, cts.Token);
        var started = await ownerClient.CallToolAsync("run_test", Args(workspaceId, ("profileId", Profile), ("testName", "FixtureTests.Passes")), cancellationToken: cts.Token);
        var runId = Structured(started).GetProperty("runId").GetString()!;

        var other = SessionOf(engine, temp, McpProfile.Programmer);
        await using var otherClient = await McpTestHost.ConnectAsync(other, McpToolTable.CreateRegistry(), cts.Token);
        var status = await otherClient.CallToolAsync("get_test_status", Args(workspaceId, ("runId", runId)), cancellationToken: cts.Token);

        Assert.AreEqual("not_found", McpTestHost.CodeOf(status));
        await WaitForRunAsync(owner, runId, cts.Token);
    }

    [TestMethod]
    public async Task RunTests_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.ReadOnly);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync(
            "run_tests",
            Args(await WorkspaceIdAsync(client, cts.Token), ("profileId", Profile)),
            cancellationToken: cts.Token);

        Assert.AreEqual("permission_denied", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task RunTests_FixtureProject_ReportsStructuredPassAndFail()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var started = await client.CallToolAsync("run_tests", Args(workspaceId, ("profileId", Profile)), cancellationToken: cts.Token);
        var runId = Structured(started).GetProperty("runId").GetString()!;
        await WaitForRunAsync(session, runId, cts.Token);

        var status = Structured(await client.CallToolAsync("get_test_status", Args(workspaceId, ("runId", runId)), cancellationToken: cts.Token));
        Assert.AreEqual("failed", status.GetProperty("status").GetString());
        Assert.AreEqual(2, status.GetProperty("passed").GetInt32());
        Assert.AreEqual(1, status.GetProperty("failed").GetInt32());
        Assert.IsFalse(status.GetProperty("partial").GetBoolean());

        var results = Structured(await client.CallToolAsync("get_test_results", Args(workspaceId, ("runId", runId)), cancellationToken: cts.Token));
        var outcomes = results.GetProperty("items").EnumerateArray()
            .Select(item => (Name: item.GetProperty("name").GetString(), Outcome: item.GetProperty("outcome").GetString()))
            .ToList();
        Assert.AreEqual(2, outcomes.Count(o => o.Name == "Passes" && o.Outcome == "passed"));
        Assert.AreEqual(1, outcomes.Count(o => o.Name == "Fails" && o.Outcome == "failed"));
    }

    [TestMethod]
    public async Task RunTest_ExactName_RunsOnlyThatTest()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var started = await client.CallToolAsync("run_test", Args(workspaceId, ("profileId", Profile), ("testName", "FixtureTests.Passes")), cancellationToken: cts.Token);
        var runId = Structured(started).GetProperty("runId").GetString()!;
        await WaitForRunAsync(session, runId, cts.Token);

        var status = Structured(await client.CallToolAsync("get_test_status", Args(workspaceId, ("runId", runId)), cancellationToken: cts.Token));
        Assert.AreEqual("completed", status.GetProperty("status").GetString());
        Assert.AreEqual(1, status.GetProperty("passed").GetInt32());
        Assert.AreEqual(0, status.GetProperty("failed").GetInt32());
    }

    [TestMethod]
    public async Task CancelTestRun_RunInProgress_ReportsCancelled()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var started = await client.CallToolAsync("run_tests", Args(workspaceId, ("profileId", Profile)), cancellationToken: cts.Token);
        var runId = Structured(started).GetProperty("runId").GetString()!;
        var cancelled = await client.CallToolAsync("cancel_test_run", Args(workspaceId, ("runId", runId)), cancellationToken: cts.Token);
        Assert.IsFalse(cancelled.IsError ?? false);
        await WaitForRunAsync(session, runId, cts.Token);

        var status = Structured(await client.CallToolAsync("get_test_status", Args(workspaceId, ("runId", runId)), cancellationToken: cts.Token));
        Assert.AreEqual("cancelled", status.GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task GetTestOutput_MalformedCursor_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var started = await client.CallToolAsync("run_test", Args(workspaceId, ("profileId", Profile), ("testName", "FixtureTests.Passes")), cancellationToken: cts.Token);
        var runId = Structured(started).GetProperty("runId").GetString()!;
        await WaitForRunAsync(session, runId, cts.Token);

        var result = await client.CallToolAsync("get_test_output", Args(workspaceId, ("runId", runId), ("cursor", "not-a-cursor")), cancellationToken: cts.Token);

        Assert.AreEqual("invalid_argument", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task RunTest_SharedBareName_RefusesWithoutStartingRun()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);
        var processesBefore = engine.Execution!.List().Count;

        var result = await client.CallToolAsync("run_test", Args(workspaceId, ("profileId", Profile), ("testName", "Passes")), cancellationToken: cts.Token);

        Assert.AreEqual("invalid_argument", McpTestHost.CodeOf(result));
        // The only process started is the discovery that resolved the name; no run was started.
        Assert.AreEqual(processesBefore + 1, engine.Execution.List().Count);
    }

    [TestMethod]
    public async Task RunTest_ClassMethodName_RunsOnlyThatTest()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var started = await client.CallToolAsync("run_test", Args(workspaceId, ("profileId", Profile), ("testName", "OtherTests.Passes")), cancellationToken: cts.Token);
        var runId = Structured(started).GetProperty("runId").GetString()!;
        await WaitForRunAsync(session, runId, cts.Token);

        var status = Structured(await client.CallToolAsync("get_test_status", Args(workspaceId, ("runId", runId)), cancellationToken: cts.Token));
        Assert.AreEqual("completed", status.GetProperty("status").GetString());
        Assert.AreEqual(1, status.GetProperty("passed").GetInt32());
        Assert.AreEqual(0, status.GetProperty("failed").GetInt32());
    }

    [TestMethod]
    public async Task DiscoverTests_PageByDiscoveryId_StartsNoProcess()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var first = Structured(await client.CallToolAsync("discover_tests", Args(workspaceId, ("profileId", Profile)), cancellationToken: cts.Token));
        var discoveryId = first.GetProperty("discoveryId").GetString()!;
        var processesAfterDiscovery = engine.Execution!.List().Count;

        var paged = Structured(await client.CallToolAsync("discover_tests", Args(workspaceId, ("discoveryId", discoveryId)), cancellationToken: cts.Token));

        Assert.AreEqual(processesAfterDiscovery, engine.Execution.List().Count);
        CollectionAssert.AreEqual(Names(first), Names(paged));
        Assert.AreEqual(discoveryId, paged.GetProperty("discoveryId").GetString());
    }

    [TestMethod]
    public async Task DiscoverTests_UnknownDiscoveryOrOrphanCursor_ReturnsError()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var unknown = await client.CallToolAsync("discover_tests", Args(workspaceId, ("discoveryId", "0123")), cancellationToken: cts.Token);
        var orphanCursor = await client.CallToolAsync("discover_tests", Args(workspaceId, ("cursor", "0123")), cancellationToken: cts.Token);

        Assert.AreEqual("not_found", McpTestHost.CodeOf(unknown));
        Assert.AreEqual("invalid_argument", McpTestHost.CodeOf(orphanCursor));
    }

    [TestMethod]
    public async Task Dispose_FinishedRun_RemovesResultsDirectory()
    {
        using var cts = new CancellationTokenSource(Limit);
        using var temp = Fixture();
        using var data = TempWorkspace.Create();
        using var engine = Open(temp, data, trusted: true);
        var session = SessionOf(engine, temp, McpProfile.Programmer);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await WorkspaceIdAsync(client, cts.Token);

        var started = await client.CallToolAsync("run_test", Args(workspaceId, ("profileId", Profile), ("testName", "FixtureTests.Passes")), cancellationToken: cts.Token);
        var runId = Structured(started).GetProperty("runId").GetString()!;
        await WaitForRunAsync(session, runId, cts.Token);
        var directory = session.TestRuns.Find(session, runId).Value.ResultsDirectory;
        Assert.IsTrue(Directory.Exists(directory), "The results directory exists while the session lives.");

        session.Dispose();

        Assert.IsFalse(Directory.Exists(directory), "Ending the session removes the run's results directory.");
    }

    private static List<string> Names(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(item => item.GetString()!).ToList();

    private static TempWorkspace Fixture()
    {
        var temp = TempWorkspace.Create();
        temp.WriteText(Manifest, Project);
        temp.WriteText("FixtureTests.cs", Source);
        return temp;
    }

    /// <summary>Opens the fixture in a headless engine; the workspace is trusted only when the test needs to run processes.</summary>
    private static GerrisEngine Open(TempWorkspace temp, TempWorkspace data, bool trusted)
    {
        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: data.Root));
        if (trusted)
        {
            Assert.IsTrue(engine.Trust!.Grant(WorkspaceRoot.Open(temp.Root).Value).IsSuccess, "The fixture workspace is trusted.");
        }

        engine.Workspaces.Open(temp.Root, watch: false);
        return engine;
    }

    private static async Task WaitForRunAsync(McpSession session, string runId, CancellationToken ct)
    {
        var run = session.TestRuns.Find(session, runId);
        Assert.IsTrue(run.IsSuccess, "The session owns the run.");
        await run.Value.Run.Execution.Completion.WaitAsync(Limit, ct);
    }
}
