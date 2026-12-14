using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-045: reload from disk; clean reloads move the version forward, dirty reloads need explicit discard.</summary>
[TestClass]
public sealed class ReloadTests
{
    [TestMethod]
    public void Reload_CleanDocumentChangedOnDisk_TakesDiskContentAsNewVersion()
    {
        using var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("proj/a.txt", "old");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(3, "!"));
        registry.Save(open.Id);
        var before = open.Document.Version;
        var changes = new List<DocumentChange>();
        open.Document.Changed += changes.Add;
        File.WriteAllText(file, "new from disk");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));

        var result = registry.Reload(open.Id);

        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        Assert.AreEqual("new from disk", open.Document.Snapshot.GetText());
        Assert.AreEqual(before.Value + 1, open.Document.Version.Value, "Reload is a new version, never an old number.");
        Assert.AreEqual(ChangeReason.Reload, changes.Single().Reason);
        Assert.IsFalse(open.Document.IsDirty);
        Assert.IsFalse(open.Document.CanUndo, "Edits from before the reload no longer apply to this text.");
        Edit(open.Document, TextEdit.Insert(0, "> "));
        Assert.IsTrue(registry.Save(open.Id).IsSuccess, "The disk stamp was refreshed, so saving is not a conflict.");
    }

    [TestMethod]
    public void Reload_DirtyDocument_RequiresExplicitDiscard()
    {
        using var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("proj/a.txt", "disk v1");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(0, "unsaved "));
        File.WriteAllText(file, "disk v2");
        var version = open.Document.Version;

        var refused = registry.Reload(open.Id);

        Assert.AreEqual(ErrorCodes.InvalidState, refused.Error!.Code);
        Assert.AreEqual("unsaved_changes", refused.Error.Details!["reason"]);
        Assert.AreEqual("unsaved disk v1", open.Document.Snapshot.GetText());
        Assert.AreEqual(version, open.Document.Version);
        Assert.IsTrue(open.Document.IsDirty);

        var discarded = registry.Reload(open.Id, discardChanges: true);

        Assert.IsTrue(discarded.IsSuccess);
        Assert.AreEqual("disk v2", open.Document.Snapshot.GetText());
        Assert.IsFalse(open.Document.IsDirty);
    }

    [TestMethod]
    public void Reload_DiskFormatChanged_AdoptsNewEncodingAndNewlines()
    {
        using var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("proj/a.txt", "a\nb\n");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        File.WriteAllBytes(file, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("a\r\nb\r\n")]);

        Assert.IsTrue(registry.Reload(open.Id).IsSuccess);

        Assert.AreEqual(new DocumentFormat(TextEncodingKind.Utf8Bom, NewlineKind.CrLf), open.Document.Format);
        Assert.AreEqual("a\r\nb\r\n", open.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Reload_FileDeletedOrNowBinary_FailsAndLeavesDocumentUntouched()
    {
        using var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("proj/a.txt", "text");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        var version = open.Document.Version;

        File.WriteAllBytes(file, [0x00, 0x01, 0x02, 0x00, 0xFF]);
        Assert.IsFalse(registry.Reload(open.Id).IsSuccess);
        File.Delete(file);
        Assert.AreEqual(ErrorCodes.NotFound, registry.Reload(open.Id).Error!.Code);

        Assert.AreEqual("text", open.Document.Snapshot.GetText());
        Assert.AreEqual(version, open.Document.Version);
    }

    private static void Edit(Document document, params TextEdit[] edits) =>
        Assert.IsTrue(document.ApplyEdits(document.Version, edits).IsSuccess);

    private static DocumentRegistry Registry(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.PathOf("proj")).Value);
}
