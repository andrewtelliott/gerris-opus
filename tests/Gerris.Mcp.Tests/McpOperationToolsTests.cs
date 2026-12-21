using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-278: status and cancel of background operations, limited to the calling session's own ids.</summary>
[TestClass]
public sealed class McpOperationToolsTests
{
    [TestMethod]
    public async Task GetOperationStatus_FinishedOwnOperation_ReturnsCompletedWithResultText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var id = Start(session, "get_editor_status", _ => Task.FromResult(TextResult("done")));
        await session.Operations.WaitAsync(session.Owner, id, cts.Token);

        var result = await client.CallToolAsync("get_operation_status", new Dictionary<string, object?> { ["operationId"] = id }, cancellationToken: cts.Token);

        var status = Structured(result);
        Assert.AreEqual("Completed", status.GetProperty("state").GetString());
        Assert.AreEqual("done", status.GetProperty("result").GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task GetOperationStatus_UnknownId_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("get_operation_status", new Dictionary<string, object?> { ["operationId"] = "00" }, cancellationToken: cts.Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual("not_found", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task GetOperationStatus_IdOfAnotherSession_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var other = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        var id = Start(other, "get_editor_status", _ => Task.FromResult(TextResult("done")));
        await other.Operations.WaitAsync(other.Owner, id, cts.Token);
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var result = await client.CallToolAsync("get_operation_status", new Dictionary<string, object?> { ["operationId"] = id }, cancellationToken: cts.Token);

        Assert.AreEqual("not_found", McpTestHost.CodeOf(result));
    }

    [TestMethod]
    public async Task CancelOperation_RunningOwnOperation_EndsCancelledAndIsIdempotent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var id = Start(session, "get_editor_status", WaitForCancel);
        var arguments = new Dictionary<string, object?> { ["operationId"] = id };

        await client.CallToolAsync("cancel_operation", arguments, cancellationToken: cts.Token);
        await session.Operations.WaitAsync(session.Owner, id, cts.Token);
        var again = await client.CallToolAsync("cancel_operation", arguments, cancellationToken: cts.Token);

        Assert.IsFalse(again.IsError ?? false);
        Assert.AreEqual("Cancelled", Structured(again).GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task CancelOperation_StartedByToolTheCallerMayNotCall_ReturnsPermissionDeniedAndKeepsRunning()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var id = Start(session, "execute_command", WaitForCancel);

        var result = await client.CallToolAsync("cancel_operation", new Dictionary<string, object?> { ["operationId"] = id }, cancellationToken: cts.Token);

        Assert.AreEqual("permission_denied", McpTestHost.CodeOf(result));
        var status = await client.CallToolAsync("get_operation_status", new Dictionary<string, object?> { ["operationId"] = id }, cancellationToken: cts.Token);
        Assert.AreEqual("Running", Structured(status).GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task GetOperationStatus_StartedBuild_AgreesWithGetBuildStatusAndCancelStopsIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "build.sh", "exec sleep 30");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("build", "build", script));
        using (engine)
        {
            using var session = McpExecutionTestKit.SessionOf(engine, temp, McpProfile.Programmer);
            await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var started = await client.CallToolAsync("build_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "build")), cancellationToken: cts.Token);
            var id = Structured(started).GetProperty("operationId").GetString()!;
            var arguments = new Dictionary<string, object?> { ["operationId"] = id };

            var viaOperation = Structured(await client.CallToolAsync("get_operation_status", arguments, cancellationToken: cts.Token));
            var viaBuild = Structured(await client.CallToolAsync("get_build_status", McpExecutionTestKit.Args(workspaceId, ("operationId", id)), cancellationToken: cts.Token));
            Assert.AreEqual(id, viaOperation.GetProperty("id").GetString());
            Assert.AreEqual("build", viaOperation.GetProperty("kind").GetString());
            Assert.AreEqual("build_project", viaOperation.GetProperty("tool").GetString());
            Assert.AreEqual(viaBuild.GetProperty("state").GetString(), viaOperation.GetProperty("state").GetString());

            var cancelled = await client.CallToolAsync("cancel_operation", arguments, cancellationToken: cts.Token);
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "build");
            var afterCancel = Structured(await client.CallToolAsync(
                "get_build_status", McpExecutionTestKit.Args(workspaceId, ("operationId", id)), cancellationToken: cts.Token));

            Assert.IsFalse(cancelled.IsError ?? false);
            Assert.AreEqual("Cancelled", afterCancel.GetProperty("state").GetString());
        }
    }

    [TestMethod]
    public async Task CancelOperation_StartedTestRun_StopsRunAndGetTestStatusReportsCancelled()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var temp = TempWorkspace.Create();
        using var data = TempWorkspace.Create();
        WriteFixture(temp);
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: data.Root));
        Assert.IsTrue(engine.Trust!.Grant(WorkspaceRoot.Open(temp.Root).Value).IsSuccess, "The fixture workspace is trusted.");
        engine.Workspaces.Open(temp.Root, watch: false);
        using var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Programmer));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
        var started = await client.CallToolAsync("run_tests", McpExecutionTestKit.Args(workspaceId, ("profileId", FixtureProfile)), cancellationToken: cts.Token);
        var id = Structured(started).GetProperty("runId").GetString()!;
        var arguments = new Dictionary<string, object?> { ["operationId"] = id };

        var viaOperation = Structured(await client.CallToolAsync("get_operation_status", arguments, cancellationToken: cts.Token));
        Assert.AreEqual("test", viaOperation.GetProperty("kind").GetString());
        Assert.AreEqual("run_tests", viaOperation.GetProperty("tool").GetString());

        var cancelled = await client.CallToolAsync("cancel_operation", arguments, cancellationToken: cts.Token);
        var finished = session.TestRuns.Find(session, id).Value.Run.Execution.Completion;
        Assert.AreSame(finished, await Task.WhenAny(finished, Task.Delay(TimeSpan.FromMinutes(2), cts.Token)), "The test run did not finish within the bound.");
        var status = await client.CallToolAsync("get_test_status", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["runId"] = id }, cancellationToken: cts.Token);

        Assert.IsFalse(cancelled.IsError ?? false);
        Assert.AreEqual("cancelled", Structured(status).GetProperty("status").GetString());
    }

    private const string FixtureManifest = "Fixture.Tests.csproj";
    private const string FixtureProfile = "mstest:" + FixtureManifest;

    private const string FixtureProject = """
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

    private const string FixtureSource = """
        [TestClass]
        public sealed class FixtureTests
        {
            [TestMethod]
            public void Passes() => Assert.AreEqual(2, 1 + 1);

            [TestMethod]
            public void Fails() => Assert.AreEqual(1, 2);
        }
        """;

    private static void WriteFixture(TempWorkspace temp)
    {
        temp.WriteText(FixtureManifest, FixtureProject);
        temp.WriteText("FixtureTests.cs", FixtureSource);
    }

    private static string Start(McpSession session, string tool, Func<CancellationToken, Task<CallToolResult>> work)
    {
        var started = session.Operations.Start(session.Owner, tool, work);
        return started.IsSuccess ? started.Value : throw new InvalidOperationException(started.Error.Message);
    }

    private static async Task<CallToolResult> WaitForCancel(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        return TextResult("unreachable");
    }

    private static CallToolResult TextResult(string text) =>
        new() { Content = [new TextContentBlock { Text = text }] };

    private static JsonElement Structured(CallToolResult result) =>
        result.StructuredContent ?? throw new InvalidOperationException("The result has no structured content.");
}
