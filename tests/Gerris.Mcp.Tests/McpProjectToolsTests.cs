using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-280: projects, run configurations and the startup project are listed and selected through MCP.</summary>
[TestClass]
public sealed class McpProjectToolsTests
{
    [TestMethod]
    public async Task ListProjects_WorkspaceWithTwoProjects_ListsWorkspaceRelativePaths()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        temp.WriteText("proj/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var listed = McpExecutionTestKit.Structured(await client.CallToolAsync("list_projects", McpExecutionTestKit.Args(workspaceId), cancellationToken: cts.Token));

            var paths = listed.GetProperty("projects").GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("path").GetString()).ToList();
            CollectionAssert.AreEquivalent(new List<string?> { "App/App.csproj", "Lib/Lib.csproj" }, paths);
        }
    }

    [TestMethod]
    public async Task ListRunConfigurations_MixedKinds_ListsOnlyRunCommandsWithoutCommandText()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var script = McpExecutionTestKit.Script(temp, "app.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp,
            McpExecutionTestKit.Command("build", "build", script) + ", " + McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var listed = McpExecutionTestKit.Structured(await client.CallToolAsync(
                "list_run_configurations", McpExecutionTestKit.Args(workspaceId), cancellationToken: cts.Token));

            var items = listed.GetProperty("items").EnumerateArray().ToList();
            Assert.HasCount(1, items);
            Assert.AreEqual("app", items[0].GetProperty("id").GetString());
            Assert.IsFalse(items[0].TryGetProperty("executable", out _), "The configuration must not expose its command.");
        }
    }

    [TestMethod]
    public async Task SelectStartupProject_ProjectInWorkspace_IsReportedByListProjects()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var selected = await client.CallToolAsync("select_startup_project", McpExecutionTestKit.Args(workspaceId, ("path", "App/App.csproj")), cancellationToken: cts.Token);
            var listed = McpExecutionTestKit.Structured(await client.CallToolAsync("list_projects", McpExecutionTestKit.Args(workspaceId), cancellationToken: cts.Token));

            Assert.IsFalse(selected.IsError ?? false);
            Assert.AreEqual("App/App.csproj", listed.GetProperty("startupProject").GetString());
        }
    }

    [TestMethod]
    public async Task SelectStartupProject_MissingProject_ReturnsNotFound()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("select_startup_project", McpExecutionTestKit.Args(workspaceId, ("path", "Nope/Nope.csproj")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task SelectStartupProject_PathEscapingWorkspace_ReturnsInvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("outside/Evil.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Full, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("select_startup_project", McpExecutionTestKit.Args(workspaceId, ("path", "../outside/Evil.csproj")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task SelectStartupProject_ReadOnlyProfile_ReturnsPermissionDenied()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, "");
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.ReadOnly, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync("select_startup_project", McpExecutionTestKit.Args(workspaceId, ("path", "App/App.csproj")), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.PermissionDenied, McpTestHost.CodeOf(result));
        }
    }

    [TestMethod]
    public async Task RunProject_CommandTextInsteadOfId_ReturnsNotFoundAndRunsNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        temp.WriteText("marker.txt", "untouched");
        var script = McpExecutionTestKit.Script(temp, "app.sh", "exit 0");
        var (engine, _) = McpExecutionTestKit.OpenTrusted(temp, McpExecutionTestKit.Command("app", "run", script));
        using (engine)
        {
            var client = await ConnectAsync(engine, temp, McpProfile.Programmer, cts.Token);
            var workspaceId = await McpDocumentTestKit.WorkspaceIdAsync(client, cts.Token);

            var result = await client.CallToolAsync(
                "run_project", McpExecutionTestKit.Args(workspaceId, ("configurationId", "rm -rf / ; " + script)), cancellationToken: cts.Token);

            Assert.IsTrue(result.IsError);
            Assert.AreEqual(ErrorCodes.NotFound, McpTestHost.CodeOf(result));
            Assert.IsEmpty(engine.Execution!.List());
        }
    }

    private static async Task<McpClient> ConnectAsync(GerrisEngine engine, TempWorkspace temp, McpProfile profile, CancellationToken ct) =>
        await McpTestHost.ConnectAsync(McpExecutionTestKit.SessionOf(engine, temp, profile), McpToolTable.CreateRegistry(), ct);
}
