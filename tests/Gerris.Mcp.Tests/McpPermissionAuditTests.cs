using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// G-288: every registered tool, called through the real client under each restricted profile. A tool outside the
/// profile must be refused before its handler runs, so nothing in the workspace changes.
/// </summary>
[TestClass]
public sealed class McpPermissionAuditTests
{
    [TestMethod]
    public void Catalog_EveryRegisteredTool_RequiresAtLeastOneScope()
    {
        var unscoped = McpToolTable.CreateRegistry().ResultContracts()
            .Select(entry => entry.Name)
            .Where(name => McpToolCatalog.Find(name)!.RequiredScopes == McpScopes.None)
            .ToList();

        CollectionAssert.AreEqual(Array.Empty<string>(), unscoped);
    }

    [TestMethod]
    public void Command_EveryNonUiCommand_DeclaresRequiredScope()
    {
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var unscoped = engine.Commands.List()
            .Where(command => !command.UiOnly && command.RequiredScopes is not { Count: > 0 })
            .Select(command => command.Id)
            .ToList();

        CollectionAssert.AreEqual(Array.Empty<string>(), unscoped);
    }

    [TestMethod]
    public async Task Call_ReadOnlyProfileEveryToolOutsideGrant_RefusedWithoutChangingWorkspace()
    {
        await AssertEveryDeniedToolRefusedAsync(McpProfile.ReadOnly);
    }

    [TestMethod]
    public async Task Call_ProgrammerProfileEveryToolOutsideGrant_RefusedWithoutChangingWorkspace()
    {
        await AssertEveryDeniedToolRefusedAsync(McpProfile.Programmer);
    }

    [TestMethod]
    public async Task Call_DebugProfileEveryToolOutsideGrant_RefusedWithoutChangingWorkspace()
    {
        await AssertEveryDeniedToolRefusedAsync(McpProfile.Debug);
    }

    private static async Task AssertEveryDeniedToolRefusedAsync(McpProfile profile)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        temp.WriteText("seed.txt", "unchanged");
        var before = Snapshot(temp.Root);

        var session = new McpSession(engine, new McpSessionOptions(temp.Root, profile));
        await using var client = await McpTestHost.ConnectAsync(session, McpToolTable.CreateRegistry(), cts.Token);
        var scopes = McpProfiles.ScopesOf(profile);
        var denied = McpToolTable.CreateRegistry().ResultContracts()
            .Select(entry => entry.Name)
            .Where(name => !McpToolCatalog.IsAllowed(name, scopes))
            .ToList();

        Assert.IsNotEmpty(denied, $"{profile} should be denied some tools.");
        var escapes = new List<string>();
        foreach (var name in denied)
        {
            var result = await client.CallToolAsync(name, new Dictionary<string, object?>(), cancellationToken: cts.Token);
            if (result.IsError != true || McpTestHost.CodeOf(result) != ErrorCodes.PermissionDenied)
            {
                escapes.Add(name);
            }
        }

        CollectionAssert.AreEqual(Array.Empty<string>(), escapes, $"{profile} reached these tools.");
        CollectionAssert.AreEqual(before, Snapshot(temp.Root), $"{profile} refused calls changed the workspace.");
    }

    private static List<string> Snapshot(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .Order(StringComparer.Ordinal)
            .ToList();
}
