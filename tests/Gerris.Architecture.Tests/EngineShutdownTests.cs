using Gerris.Core.Documents;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-059: engine shutdown closes the shared workspace and everything it owns, once.</summary>
[TestClass]
public sealed class EngineShutdownTests
{
    [TestMethod]
    public void Dispose_ClosesWorkspaceDiscardsUnsavedAndReleasesOwnedResourcesOnce()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "on disk");
        var engine = HeadlessHost.CreateEngine();
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        var releases = 0;
        workspace.Own(new Callback(() => releases++));
        var document = workspace.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "unsaved ")]);

        engine.Dispose();
        engine.Dispose();

        Assert.IsNull(engine.Workspaces.Current);
        Assert.IsTrue(workspace.IsClosed);
        Assert.AreEqual(1, releases);
        Assert.IsEmpty(workspace.Documents.OpenDocuments);
        Assert.AreEqual("on disk", File.ReadAllText(temp.PathOf("proj/a.txt")));
    }

    private sealed class Callback(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
