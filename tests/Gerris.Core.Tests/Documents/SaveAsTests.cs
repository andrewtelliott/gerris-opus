using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-043: save-as moves registry identity on success and changes nothing on failure.</summary>
[TestClass]
public sealed class SaveAsTests
{
    [TestMethod]
    public void SaveAs_NewPath_WritesFileAndMovesIdentityKeepingLiveDocument()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/old.txt", "draft");
        workspace.CreateDirectory("proj/sub");
        var registry = Registry(workspace);
        var open = registry.Open("old.txt").Value;
        Edit(open.Document, TextEdit.Insert(5, " v2"));
        var version = open.Document.Version;

        var moved = registry.SaveAs(open.Id, "sub/new.txt");

        Assert.IsTrue(moved.IsSuccess, moved.Error?.ToString());
        Assert.AreSame(open, moved.Value);
        Assert.AreEqual("sub/new.txt", open.Id.Path.Value);
        Assert.AreEqual("draft v2", File.ReadAllText(workspace.PathOf("proj/sub/new.txt")));
        Assert.AreEqual("draft", File.ReadAllText(workspace.PathOf("proj/old.txt")), "The original file is left as it was on disk.");
        Assert.AreSame(open, registry.Find("sub/new.txt"));
        Assert.IsNull(registry.Find("old.txt"));
        Assert.IsFalse(open.Document.IsDirty);
        Assert.AreEqual(version, open.Document.Version, "Saving never changes the content version.");
        Assert.IsTrue(open.Document.CanUndo, "Undo history moves with the document.");

        var reopenedOld = registry.Open("old.txt").Value;
        Assert.AreNotSame(open.Document, reopenedOld.Document);
        Assert.AreEqual("draft", reopenedOld.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void SaveAs_ExistingTargetWithoutOverwrite_FailsAndRetainsOriginalIdentity()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "mine");
        workspace.WriteText("proj/b.txt", "theirs");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "!"));

        var result = registry.SaveAs(open.Id, "b.txt");

        Assert.AreEqual(ErrorCodes.AlreadyExists, result.Error!.Code);
        AssertIdentityRetained(registry, open, "a.txt");
        Assert.AreEqual("theirs", File.ReadAllText(workspace.PathOf("proj/b.txt")));
        Assert.IsNull(registry.Find("b.txt"));

        var overwritten = registry.SaveAs(open.Id, "b.txt", overwrite: true);
        Assert.IsTrue(overwritten.IsSuccess);
        Assert.AreEqual("mine!", File.ReadAllText(workspace.PathOf("proj/b.txt")));
    }

    [TestMethod]
    public void SaveAs_TargetIsAnotherOpenDocument_FailsWithoutTouchingEither()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "a");
        workspace.WriteText("proj/b.txt", "b");
        var registry = Registry(workspace);
        var a = registry.Open("a.txt").Value;
        var b = registry.Open("b.txt").Value;

        var result = registry.SaveAs(a.Id, "b.txt", overwrite: true);

        Assert.AreEqual(ErrorCodes.AlreadyExists, result.Error!.Code);
        AssertIdentityRetained(registry, a, "a.txt");
        Assert.AreSame(b, registry.Find("b.txt"));
        Assert.AreEqual("b", File.ReadAllText(workspace.PathOf("proj/b.txt")));
    }

    [TestMethod]
    [DataRow("../outside.txt", DisplayName = "escapes the workspace")]
    [DataRow("missing-dir/x.txt", DisplayName = "directory does not exist")]
    public void SaveAs_InvalidTarget_FailsAndRetainsOriginalIdentity(string target)
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "a");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(1, "b"));

        var result = registry.SaveAs(open.Id, target);

        Assert.IsFalse(result.IsSuccess);
        AssertIdentityRetained(registry, open, "a.txt");
        Assert.IsTrue(open.Document.IsDirty);
        Assert.IsFalse(File.Exists(workspace.PathOf("outside.txt")));
        Assert.IsTrue(registry.Open("a.txt").IsSuccess);
    }

    [TestMethod]
    public void SaveAs_FailedSave_ReservationDoesNotBlockLaterOpenOfTarget()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "a");
        workspace.WriteText("proj/b.txt", "b on disk");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;

        Assert.IsFalse(registry.SaveAs(open.Id, "b.txt").IsSuccess);

        var b = registry.Open("b.txt");
        Assert.IsTrue(b.IsSuccess);
        Assert.AreEqual("b on disk", b.Value.Document.Snapshot.GetText());
        Assert.AreSame(b.Value, registry.Open("b.txt").Value);
    }

    private static void AssertIdentityRetained(DocumentRegistry registry, OpenDocument open, string path)
    {
        Assert.AreEqual(path, open.Id.Path.Value);
        Assert.AreSame(open, registry.Find(path));
    }

    private static void Edit(Document document, params TextEdit[] edits) =>
        Assert.IsTrue(document.ApplyEdits(document.Version, edits).IsSuccess);

    private static DocumentRegistry Registry(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.PathOf("proj")).Value);
}
