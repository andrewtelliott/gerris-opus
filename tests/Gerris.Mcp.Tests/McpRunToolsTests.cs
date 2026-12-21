using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-271: declared run commands start through MCP, capture output and exit, and only for trusted workspaces.</summary>
[TestClass]
public sealed class McpRunToolsTests
{
    [TestMethod]
    public async Task RunProject_DeclaredRun_CapturesOutputAndExitThroughStatusAndOutput()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "echo out-line\necho err-line 1>&2\nexit 3");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var session = McpExecutionTestKit.SessionOf(engine, temp, McpProfile.Programmer);
            await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var started = await client.CallToolAsync("run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "app")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "app");

            var status = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_process_status", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));
            var output = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_process_output", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));

            Assert.AreEqual("Failed", status.GetProperty("state").GetString());
            Assert.AreEqual(3, status.GetProperty("exitCode").GetInt32());
            var text = output.GetProperty("text").GetString()!;
            StringAssert.Contains(text, "out-line");
            StringAssert.Contains(text, "err-line");
        }
    }

    [TestMethod]
    public async Task RunProject_UnknownConfiguration_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "missing")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task RunProject_BuildConfiguration_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "build.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("build", "build", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "build")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
            Assert.IsEmpty(engine.Execution!.List());
        }
    }

    [TestMethod]
    public async Task RunProject_UntrustedWorkspace_ReturnsPermissionDeniedWithTrustHintAndStartsNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("app", "run", script), trusted: false);
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "app")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
            StringAssert.Contains(McpExecutionTestKit.Structured(result).GetProperty("message").GetString()!, "Trust the workspace in the Gerris app");
            Assert.IsEmpty(engine.Execution!.List());
        }
    }

    [TestMethod]
    public async Task RunProject_ReadOnlyProfile_ReturnsPermissionDeniedAndStartsNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "app")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
            Assert.IsEmpty(engine.Execution!.List());
        }
    }

    [TestMethod]
    public async Task StopProcess_RunningOperation_StopsItAndStatusIsCancelled()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "exec sleep 30");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var started = await client.CallToolAsync("run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "app")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;

            var stopped = await client.CallToolAsync("stop_process", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token);
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "app");
            var status = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_process_status", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));

            Assert.IsFalse(stopped.IsError ?? false);
            Assert.AreEqual("Cancelled", status.GetProperty("state").GetString());
        }
    }

    [TestMethod]
    public async Task StopProcess_OperationFromAnotherSession_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "exec sleep 30");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var owner = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var ownerWorkspaceId = await McpDocumentTestKit.WorkspaceIdAsync(owner, cts.Token);
            var started = await owner.CallToolAsync("run_project", McpExecutionTestKit.Args(ownerWorkspaceId, ("configurationId", "app")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;

            var other = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var otherWorkspaceId = await McpDocumentTestKit.WorkspaceIdAsync(other, cts.Token);
            var result = await other.CallToolAsync("stop_process", McpExecutionTestKit.Args(otherWorkspaceId, ("operationId", operationId)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
            foreach (var operation in engine.Execution!.List())
            {
                engine.Execution.Stop(operation.Id);
            }

            await McpExecutionTestKit.AwaitFinishedAsync(engine, "app");
        }
    }

    [TestMethod]
    public async Task GetProcessOutput_OutputLargerThanOnePage_ReturnsNextCursorAndRemainder()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "head -c 100000 /dev/zero | tr '\\0' a");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var started = await client.CallToolAsync("run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "app")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "app");

            var first = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_process_output", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));
            var cursor = first.GetProperty("nextCursor").GetString();
            var second = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_process_output", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId), ("cursor", cursor)), cancellationToken: cts.Token));

            Assert.IsNotNull(cursor);
            Assert.IsTrue(first.GetProperty("text").GetString()!.Length + second.GetProperty("text").GetString()!.Length >= 100000);
        }
    }

    [TestMethod]
    public async Task Dispose_SessionWithRunningProcess_StopsOnlyThatSessionsProcess()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "loop.sh", "sleep 60");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("first", "run", script) + ", " + McpExecutionTestKit.Command("second", "run", script));
        using (engine)
        {
            var sessionA = McpExecutionTestKit.SessionOf(engine, temp, McpProfile.Programmer);
            var clientA = await McpTestHost.ConnectAsync(sessionA, McpToolTable.CreateRegistry(), cts.Token);
            var workspaceA = await McpDocumentTestKit.WorkspaceIdAsync(clientA, cts.Token);
            var operationA = await StartAsync(clientA, workspaceA, "first", cts.Token);

            var sessionB = McpExecutionTestKit.SessionOf(engine, temp, McpProfile.Programmer);
            await using var clientB = await McpTestHost.ConnectAsync(sessionB, McpToolTable.CreateRegistry(), cts.Token);
            var workspaceB = await McpDocumentTestKit.WorkspaceIdAsync(clientB, cts.Token);
            var operationB = await StartAsync(clientB, workspaceB, "second", cts.Token);

            await clientA.DisposeAsync();
            sessionA.Dispose();
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "first");
            Assert.AreEqual("Cancelled", engine.Execution!.List().Single(op => op.CommandId == "first").Snapshot().State.ToString());

            var statusB = McpExecutionTestKit.Structured(await clientB.CallToolAsync(
                "get_process_status", McpExecutionTestKit.Args(workspaceB, ("operationId", operationB)), cancellationToken: cts.Token));
            Assert.AreEqual("Running", statusB.GetProperty("state").GetString());

            var foreign = await clientB.CallToolAsync(
                "get_process_status", McpExecutionTestKit.Args(workspaceB, ("operationId", operationA)), cancellationToken: cts.Token);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(foreign));

            sessionB.Dispose();
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "second");
        }
    }

    private static async Task<string> StartAsync(McpClient client, string workspaceId, string configurationId, CancellationToken ct) =>
        McpExecutionTestKit.Structured(await client.CallToolAsync(
            "run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", configurationId)), cancellationToken: ct))
            .GetProperty("operationId").GetString()!;

    private static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, McpProfile profile, CancellationToken ct) =>
        await McpTestHost.ConnectAsync(McpExecutionTestKit.SessionOf(engine, temp, profile), McpToolTable.CreateRegistry(), ct);
}
