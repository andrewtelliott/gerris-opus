using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-044: closing dirty documents follows an explicit reject/discard/save policy.</summary>
[TestClass]
public sealed class CloseTests
{
    [TestMethod]
    [DataRow(DirtyClosePolicy.Reject)]
    [DataRow(DirtyClosePolicy.Discard)]
    [DataRow(DirtyClosePolicy.Save)]
    public void Close_CleanDocument_ClosesUnderEveryPolicyWithoutWriting(DirtyClosePolicy policy)
    {
        using var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("proj/a.txt", "clean");
        var stamp = File.GetLastWriteTimeUtc(file);
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;

        Assert.IsTrue(registry.Close(open.Id, policy).IsSuccess);

        Assert.IsNull(registry.Find("a.txt"));
        Assert.AreEqual(stamp, File.GetLastWriteTimeUtc(file));
    }

    [TestMethod]
    public void Close_DirtyWithReject_RefusesAndKeepsDocumentOpenAndDirty()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));

        var result = registry.Close(open.Id);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual("unsaved_changes", result.Error.Details!["reason"]);
        Assert.AreSame(open, registry.Find("a.txt"));
        Assert.IsTrue(open.Document.IsDirty);
        Assert.AreEqual("base+edit", open.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Close_DirtyWithDiscard_ClosesAndDropsChanges()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));

        Assert.IsTrue(registry.Close(open.Id, DirtyClosePolicy.Discard).IsSuccess);

        Assert.IsNull(registry.Find("a.txt"));
        Assert.AreEqual("base", File.ReadAllText(workspace.PathOf("proj/a.txt")));
        Assert.AreEqual("base", registry.Open("a.txt").Value.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Close_DirtyWithSave_WritesThenCloses()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));

        Assert.IsTrue(registry.Close(open.Id, DirtyClosePolicy.Save).IsSuccess);

        Assert.IsNull(registry.Find("a.txt"));
        Assert.AreEqual("base+edit", File.ReadAllText(workspace.PathOf("proj/a.txt")));
    }

    [TestMethod]
    public void Close_DirtyWithSaveThatFails_LeavesDocumentOpenAndDirty()
    {
        using var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));
        File.WriteAllText(file, "external change");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));

        var result = registry.Close(open.Id, DirtyClosePolicy.Save);

        Assert.AreEqual(ErrorCodes.Conflict, result.Error!.Code);
        Assert.AreSame(open, registry.Find("a.txt"));
        Assert.IsTrue(open.Document.IsDirty);
        Assert.AreEqual("external change", File.ReadAllText(file));
    }

    [TestMethod]
    public void Close_DocumentNotOpen_ReturnsNotFound()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "x");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        registry.Close(open.Id);

        Assert.AreEqual(ErrorCodes.NotFound, registry.Close(open.Id).Error!.Code);
    }

    private static void Edit(Document document, params TextEdit[] edits) =>
        Assert.IsTrue(document.ApplyEdits(document.Version, edits).IsSuccess);

    private static DocumentRegistry Registry(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.PathOf("proj")).Value);
}
