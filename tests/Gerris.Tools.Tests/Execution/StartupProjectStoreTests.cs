using System.Text.Json.Nodes;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>G-206: the startup project persists per workspace, is invalidated when deleted, and is never a solution.</summary>
[TestClass]
public sealed class StartupProjectStoreTests
{
    [TestMethod]
    public void Select_ThenNewStoreInstance_GetReturnsSelectedProjectFromHostFile()
    {
        using var workspace = TempWorkspace.Create();
        using var host = TempWorkspace.Create();
        workspace.WriteText("src/App/App.csproj", "<Project />");
        var root = OpenRoot(workspace);
        var hostFile = host.PathOf("startup.json");

        Assert.IsTrue(new StartupProjectStore(hostFile).Select(root, "src/App/App.csproj").IsSuccess);

        var status = new StartupProjectStore(hostFile).Get(root).Value;
        Assert.AreEqual("src/App/App.csproj", status.Project!.Value.Value);
        Assert.IsNull(status.Invalidated);
        Assert.IsTrue(File.Exists(hostFile));
    }

    [TestMethod]
    public void Select_Solution_ReturnsInvalidArgumentAndStoresNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var host = TempWorkspace.Create();
        workspace.WriteText("App.slnx", "<Solution />");
        var root = OpenRoot(workspace);
        var store = new StartupProjectStore(host.PathOf("startup.json"));

        var result = store.Select(root, "App.slnx");

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.IsNull(store.Get(root).Value.Project);
    }

    [TestMethod]
    [DataRow("src/Missing/Missing.csproj")]
    [DataRow("src/App/bin/Debug/Copied.csproj")]
    public void Select_NotDiscoveredProject_ReturnsNotFound(string path)
    {
        using var workspace = TempWorkspace.Create();
        using var host = TempWorkspace.Create();
        workspace.WriteText("src/App/bin/Debug/Copied.csproj", "<Project />");
        var root = OpenRoot(workspace);

        var result = new StartupProjectStore(host.PathOf("startup.json")).Select(root, path);

        Assert.AreEqual(ErrorCodes.NotFound, result.Error!.Code);
    }

    [TestMethod]
    public void Get_SelectedProjectDeleted_InvalidatesSelectionAndDoesNotReturnWhenFileReappears()
    {
        using var workspace = TempWorkspace.Create();
        using var host = TempWorkspace.Create();
        workspace.WriteText("src/App/App.csproj", "<Project />");
        var root = OpenRoot(workspace);
        var hostFile = host.PathOf("startup.json");
        Assert.IsTrue(new StartupProjectStore(hostFile).Select(root, "src/App/App.csproj").IsSuccess);
        File.Delete(workspace.PathOf("src/App/App.csproj"));

        var status = new StartupProjectStore(hostFile).Get(root).Value;

        Assert.IsNull(status.Project);
        Assert.AreEqual("src/App/App.csproj", status.Invalidated!.Value.Value);

        workspace.WriteText("src/App/App.csproj", "<Project />");
        Assert.IsNull(new StartupProjectStore(hostFile).Get(root).Value.Project);
    }

    [TestMethod]
    public void Get_StoredSolution_ReturnsInvalidState()
    {
        using var workspace = TempWorkspace.Create();
        using var host = TempWorkspace.Create();
        workspace.WriteText("App.slnx", "<Solution />");
        var root = OpenRoot(workspace);
        var hostFile = host.PathOf("startup.json");
        File.WriteAllText(hostFile, new JsonObject { ["version"] = 1, ["workspaces"] = new JsonObject { [root.Rules.Key(root.Path)] = "App.slnx" } }.ToJsonString());

        var result = new StartupProjectStore(hostFile).Get(root);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
    }

    [TestMethod]
    public void Get_DamagedFile_ReturnsInvalidStateAndLeavesFileUnchanged()
    {
        using var workspace = TempWorkspace.Create();
        using var host = TempWorkspace.Create();
        var root = OpenRoot(workspace);
        var hostFile = host.PathOf("startup.json");
        File.WriteAllText(hostFile, "{ not json");

        var result = new StartupProjectStore(hostFile).Get(root);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual("{ not json", File.ReadAllText(hostFile));
    }

    [TestMethod]
    public void Select_TwoWorkspacesInOneFile_EachKeepsItsOwnProject()
    {
        using var first = TempWorkspace.Create();
        using var second = TempWorkspace.Create();
        using var host = TempWorkspace.Create();
        first.WriteText("A/A.csproj", "<Project />");
        second.WriteText("B/B.csproj", "<Project />");
        var hostFile = host.PathOf("startup.json");
        var firstRoot = OpenRoot(first);
        var secondRoot = OpenRoot(second);

        Assert.IsTrue(new StartupProjectStore(hostFile).Select(firstRoot, "A/A.csproj").IsSuccess);
        Assert.IsTrue(new StartupProjectStore(hostFile).Select(secondRoot, "B/B.csproj").IsSuccess);

        var store = new StartupProjectStore(hostFile);
        Assert.AreEqual("A/A.csproj", store.Get(firstRoot).Value.Project!.Value.Value);
        Assert.AreEqual("B/B.csproj", store.Get(secondRoot).Value.Project!.Value.Value);
    }

    [TestMethod]
    public void Clear_AfterSelect_GetReturnsNoProject()
    {
        using var workspace = TempWorkspace.Create();
        using var host = TempWorkspace.Create();
        workspace.WriteText("src/App/App.csproj", "<Project />");
        var root = OpenRoot(workspace);
        var store = new StartupProjectStore(host.PathOf("startup.json"));
        Assert.IsTrue(store.Select(root, "src/App/App.csproj").IsSuccess);

        Assert.IsTrue(store.Clear(root).IsSuccess);

        Assert.IsNull(store.Get(root).Value.Project);
    }

    private static WorkspaceRoot OpenRoot(TempWorkspace workspace) => WorkspaceRoot.Open(workspace.Root).Value;
}
