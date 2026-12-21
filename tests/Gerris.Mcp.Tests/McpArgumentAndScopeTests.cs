using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>Required arguments are enforced, and every profile's denials match the tool catalog's scopes.</summary>
[TestClass]
public sealed class McpArgumentAndScopeTests
{
    [TestMethod]
    public async Task CallTool_MissingRequiredArgument_InvalidArgument()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);

        var workspace = new Dictionary<string, object?> { ["workspaceId"] = "ws" };
        var cases = new (string Tool, Dictionary<string, object?> Args)[]
        {
            ("open_workspace", new()),
            ("close_workspace", new()),
            ("get_workspace_tree", new()),
            ("list_files", new()),
            ("get_file_info", workspace),
            ("create_file", workspace),
            ("create_directory", workspace),
            ("rename_path", new(workspace) { ["path"] = "a.txt" }),
            ("move_path", new(workspace) { ["source"] = "a.txt" }),
            ("copy_path", new(workspace) { ["source"] = "a.txt" }),
            ("delete_path", workspace),
        };

        foreach (var (tool, args) in cases)
        {
            var result = await client.CallToolAsync(tool, args, cancellationToken: cts.Token);
            Assert.AreEqual(ErrorCodes.InvalidArgument, McpTestHost.CodeOf(result), tool);
        }
    }

    [TestMethod]
    public async Task CallTool_EveryProfile_DenialMatchesCatalogScopes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);

        foreach (var profile in Enum.GetValues<McpProfile>())
        {
            var session = new McpSession(engine, new McpSessionOptions(temp.Root, profile));
            await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
            var scopes = McpProfiles.ScopesOf(profile);

            foreach (var tool in await client.ListToolsAsync(cancellationToken: cts.Token))
            {
                var result = await client.CallToolAsync(tool.Name, new Dictionary<string, object?>(), cancellationToken: cts.Token);
                var denied = result.IsError == true
                    && result.StructuredContent?.GetProperty("code").GetString() == ErrorCodes.PermissionDenied;

                Assert.AreEqual(!McpToolCatalog.IsAllowed(tool.Name, scopes), denied, $"{profile}/{tool.Name}");
            }
        }
    }
}
