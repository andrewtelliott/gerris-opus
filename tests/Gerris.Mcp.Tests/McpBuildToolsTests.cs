using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-270: build, clean and cancel start declared commands; diagnostics are parsed from the real build output.</summary>
[TestClass]
public sealed class McpBuildToolsTests
{
    private const string BrokenProgram = "class Program { static void Main() { int x = \"not an int\"; } }\n";

    [TestMethod]
    public async Task BuildProject_RealOfflineBuildWithCompileError_ReturnsStructuredDiagnostics()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
        temp.WriteText("proj/Program.cs", BrokenProgram);
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("build", "build", RepoPaths.DotnetHost, "build", "--nologo"));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var started = await client.CallToolAsync("build_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "build")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "build");

            var status = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_build_status", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));
            var diagnostics = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_build_diagnostics", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));

            Assert.AreEqual("Failed", status.GetProperty("state").GetString());
            var error = diagnostics.GetProperty("items").EnumerateArray()
                .Single(item => item.GetProperty("code").GetString() == "CS0029");
            Assert.AreEqual("Program.cs", Path.GetFileName(error.GetProperty("file").GetString()));
            Assert.AreEqual(1, error.GetProperty("line").GetInt32());
        }
    }

    [TestMethod]
    public async Task BuildProject_UnknownConfiguration_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("build_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "nope")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task BuildProject_RunConfiguration_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("build_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "app")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task BuildProject_UntrustedWorkspace_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "build.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("build", "build", script), trusted: false);
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("build_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "build")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
            Assert.IsEmpty(engine.Execution!.List());
        }
    }

    [TestMethod]
    public async Task CleanProject_DeclaredClean_StartsCleanOperation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "clean.sh", "echo cleaned");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("clean", "clean", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var started = await client.CallToolAsync("clean_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "clean")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "clean");
            var status = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_build_status", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));

            Assert.AreEqual("Succeeded", status.GetProperty("state").GetString());
            Assert.AreEqual(0, status.GetProperty("exitCode").GetInt32());
        }
    }

    [TestMethod]
    public async Task CancelBuild_RunningBuild_CancelsIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "build.sh", "exec sleep 30");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("build", "build", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var started = await client.CallToolAsync("build_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "build")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;

            var cancelled = await client.CallToolAsync("cancel_build", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token);
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "build");
            var status = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_build_status", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));

            Assert.IsFalse(cancelled.IsError ?? false);
            Assert.AreEqual("Cancelled", status.GetProperty("state").GetString());
        }
    }

    [TestMethod]
    public async Task GetBuildDiagnostics_OperationFromAnotherSession_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "build.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("build", "build", script));
        using (engine)
        {
            var owner = await ConnectAsync(engine, temp, cts.Token);
            var ownerWorkspaceId = await McpDocumentTestKit.WorkspaceIdAsync(owner, cts.Token);
            var started = await owner.CallToolAsync("build_project", McpExecutionTestKit.Args(ownerWorkspaceId, ("configurationId", "build")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;

            var other = await ConnectAsync(engine, temp, cts.Token);
            var otherWorkspaceId = await McpDocumentTestKit.WorkspaceIdAsync(other, cts.Token);
            var result = await other.CallToolAsync("get_build_diagnostics", McpExecutionTestKit.Args(otherWorkspaceId, ("operationId", operationId)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task ListBuildConfigurations_MixedKinds_ListsOnlyBuildCommands()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp,
            McpExecutionTestKit.Command("build", "build", script) + ", " + McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var listed = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "list_build_configurations", McpExecutionTestKit.Args(workspaceId), cancellationToken: cts.Token));

            var ids = listed.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToList();
            CollectionAssert.AreEqual(new List<string?> { "build" }, ids);
        }
    }

    [TestMethod]
    public async Task GetBuildDiagnostics_OutputBeyondOneResult_PagesWithCursor()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "build.sh", "i=0; while [ $i -lt 1000 ]; do echo \"Program.cs(1,1): error CS0001: boom number $i\"; i=$((i+1)); done");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("build", "build", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);
            var started = await client.CallToolAsync("build_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "build")), cancellationToken: cts.Token);
            var operationId = McpExecutionTestKit.Structured(started).GetProperty("operationId").GetString()!;
            await McpExecutionTestKit.AwaitFinishedAsync(engine, "build");

            var first = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_build_diagnostics", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId)), cancellationToken: cts.Token));
            var cursor = first.GetProperty("nextCursor").GetString();
            var second = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "get_build_diagnostics", McpExecutionTestKit.Args(workspaceId, ("operationId", operationId), ("cursor", cursor)), cancellationToken: cts.Token));

            Assert.IsNotNull(cursor);
            Assert.IsGreaterThan(0, second.GetProperty("items").GetArrayLength());
        }
    }

    private static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, CancellationToken ct) =>
        await McpTestHost.ConnectAsync(McpExecutionTestKit.SessionOf(engine, temp, McpProfile.Programmer), McpToolTable.CreateRegistry(), ct);
}
