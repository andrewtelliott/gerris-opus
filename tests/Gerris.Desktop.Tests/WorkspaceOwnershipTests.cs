using Gerris.Desktop.Session;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>G-286: the desktop warns, and does not block, when another host already owns the open workspace.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class WorkspaceOwnershipTests
{
    [TestMethod]
    public void Open_RootHeldByHeadless_WarningNamesTheOtherHost()
    {
        UiSession.Run(() =>
        {
            using var temp = TempWorkspace.Create();
            temp.WriteText("a.txt", "x");
            using var data = TempWorkspace.Create("ownership-data");
            using var held = WorkspaceOwnerLock.Acquire(data.Root, temp.Root, "headless").Value;
            using var engine = DesktopHost.CreateEngine();
            using var ownership = new WorkspaceOwnership(engine, data.Root);

            engine.Workspaces.Open(temp.Root);

            Assert.IsNotNull(ownership.Warning);
            StringAssert.Contains(ownership.Warning, "already open in the headless host");
            Assert.IsNotNull(engine.Workspaces.Current, "the warning must not block opening the workspace");
        });
    }

    [TestMethod]
    public void Open_RootFree_NoWarning()
    {
        UiSession.Run(() =>
        {
            using var temp = TempWorkspace.Create();
            temp.WriteText("a.txt", "x");
            using var data = TempWorkspace.Create("ownership-data");
            using var engine = DesktopHost.CreateEngine();
            using var ownership = new WorkspaceOwnership(engine, data.Root);

            engine.Workspaces.Open(temp.Root);

            Assert.IsNull(ownership.Warning);
        });
    }
}
