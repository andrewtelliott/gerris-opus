using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-049: one workspace root at a time; close releases what the workspace owns.</summary>
[TestClass]
public sealed class WorkspaceServiceTests
{
    [TestMethod]
    public void Open_SecondRootWhileOpen_IsRefusedUntilFirstIsClosed()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("one");
        temp.CreateDirectory("two");
        var service = new WorkspaceService();
        var first = service.Open(temp.PathOf("one"), watch: false).Value;

        var refused = service.Open(temp.PathOf("two"), watch: false);

        Assert.AreEqual(ErrorCodes.InvalidState, refused.Error!.Code);
        Assert.AreSame(first, service.Current);
        Assert.IsTrue(service.Close().IsSuccess);
        var second = service.Open(temp.PathOf("two"), watch: false);
        Assert.IsTrue(second.IsSuccess);
        Assert.AreSame(second.Value, service.Current);
    }

    [TestMethod]
    public void Open_SameRootAgainWithDifferentSpelling_ReturnsTheOpenWorkspace()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj/sub");
        var service = new WorkspaceService();
        var first = service.Open(temp.PathOf("proj"), watch: false).Value;

        var again = service.Open(Path.Combine(temp.PathOf("proj/sub"), "..") + Path.DirectorySeparatorChar, watch: false);

        Assert.AreSame(first, again.Value);
    }

    [TestMethod]
    public void Close_ReleasesOwnedResourcesNewestFirstAndClosesDocuments()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "a");
        var service = new WorkspaceService();
        var workspace = service.Open(temp.PathOf("proj"), watch: false).Value;
        var released = new List<string>();
        workspace.Own(new Resource("watcher", released));
        workspace.Own(new Resource("provider", released));
        workspace.Documents.Open("a.txt");
        var changes = new List<Workspace?>();
        service.CurrentChanged += changes.Add;

        var closed = service.Close();

        Assert.IsTrue(closed.IsSuccess);
        CollectionAssert.AreEqual(new[] { "provider", "watcher" }, released);
        Assert.IsEmpty(workspace.Documents.OpenDocuments);
        Assert.IsTrue(workspace.IsClosed);
        Assert.IsNull(service.Current);
        CollectionAssert.AreEqual(new Workspace?[] { null }, changes);
        Assert.ThrowsExactly<ObjectDisposedException>(() => workspace.Own(new Resource("late", released)));
    }

    [TestMethod]
    public void Close_WithDirtyDocumentUnderReject_KeepsEverythingOpen_DiscardCloses()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "a");
        var service = new WorkspaceService();
        var workspace = service.Open(temp.PathOf("proj"), watch: false).Value;
        var released = new List<string>();
        workspace.Own(new Resource("watcher", released));
        var document = workspace.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(1, "!")]);

        var refused = service.Close();

        Assert.AreEqual("unsaved_changes", refused.Error!.Details!["reason"]);
        Assert.AreSame(workspace, service.Current);
        Assert.IsEmpty(released, "Nothing may be released while the close is refused.");
        Assert.IsNotNull(workspace.Documents.Find("a.txt"));

        Assert.IsTrue(service.Close(DirtyClosePolicy.Discard).IsSuccess);
        Assert.HasCount(1, released);
        Assert.AreEqual("a", File.ReadAllText(temp.PathOf("proj/a.txt")));
    }

    [TestMethod]
    public void Close_WithSavePolicy_WritesDirtyDocumentsThenCloses()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "a");
        var service = new WorkspaceService();
        var document = service.Open(temp.PathOf("proj"), watch: false).Value.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(1, "!")]);

        Assert.IsTrue(service.Close(DirtyClosePolicy.Save).IsSuccess);

        Assert.AreEqual("a!", File.ReadAllText(temp.PathOf("proj/a.txt")));
        Assert.IsNull(service.Current);
    }

    [TestMethod]
    public void Close_ResourceThrows_OthersStillReleasedAndFailureReported()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");
        var service = new WorkspaceService();
        var workspace = service.Open(temp.PathOf("proj"), watch: false).Value;
        var released = new List<string>();
        workspace.Own(new Resource("first", released));
        workspace.Own(new Resource("broken", released, fail: true));

        var result = service.Close();

        Assert.AreEqual(ErrorCodes.Internal, result.Error!.Code);
        CollectionAssert.AreEqual(new[] { "broken", "first" }, released);
        Assert.IsNull(service.Current, "The workspace is closed even when a resource fails to release.");
        Assert.IsTrue(service.Close().IsSuccess, "Closing again is a no-op.");
    }

    [TestMethod]
    public void Open_MissingRoot_FailsAndLeavesNoWorkspace()
    {
        using var temp = TempWorkspace.Create();
        var service = new WorkspaceService();

        Assert.IsFalse(service.Open(temp.PathOf("missing"), watch: false).IsSuccess);
        Assert.IsNull(service.Current);
    }

    private sealed class Resource(string name, List<string> released, bool fail = false) : IDisposable
    {
        public void Dispose()
        {
            released.Add(name);
            if (fail)
            {
                throw new InvalidOperationException("simulated release failure");
            }
        }
    }
}
