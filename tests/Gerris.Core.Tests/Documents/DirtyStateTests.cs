using Gerris.Core.Documents;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-041: dirty state follows content identity relative to the last load/save.</summary>
[TestClass]
public sealed class DirtyStateTests
{
    [TestMethod]
    public void Edit_MarksDirty_UndoBackToLoadedContentClearsIt_RedoMarksAgain()
    {
        var document = NewDocument("loaded");
        Assert.IsFalse(document.IsDirty);

        Edit(document, TextEdit.Insert(6, "!"));
        Assert.IsTrue(document.IsDirty);
        Edit(document, TextEdit.Insert(0, "> "));
        document.Undo();
        Assert.IsTrue(document.IsDirty, "Still one edit away from the loaded content.");
        document.Undo();
        Assert.IsFalse(document.IsDirty);
        document.Redo();
        Assert.IsTrue(document.IsDirty);
    }

    [TestMethod]
    public void MarkSaved_ClearsDirty_AndUndoAwayFromSavedContentMakesItDirtyAgain()
    {
        var document = NewDocument("v1");
        Edit(document, TextEdit.Insert(2, " v2"));

        document.MarkSaved(document.CaptureSavePoint());
        Assert.IsFalse(document.IsDirty);

        document.Undo();
        Assert.IsTrue(document.IsDirty, "The content now differs from what was saved.");
        document.Redo();
        Assert.IsFalse(document.IsDirty, "Redo returns to exactly the saved content.");
    }

    [TestMethod]
    public void MarkSaved_WithSavePointCapturedBeforeLaterEdits_LeavesDocumentDirty()
    {
        var document = NewDocument("a");
        Edit(document, TextEdit.Insert(1, "b"));
        var savePoint = document.CaptureSavePoint();
        Edit(document, TextEdit.Insert(2, "c"));

        document.MarkSaved(savePoint);

        Assert.IsTrue(document.IsDirty, "Edits made while the save was writing are not on disk.");
        document.Undo();
        Assert.IsFalse(document.IsDirty);
        Assert.AreEqual("ab", document.Snapshot.GetText());
    }

    [TestMethod]
    public void DirtyChanged_FiresOnlyOnTransitions()
    {
        var document = NewDocument("x");
        var transitions = new List<bool>();
        document.DirtyChanged += transitions.Add;

        Edit(document, TextEdit.Insert(1, "1"));
        Edit(document, TextEdit.Insert(2, "2"));
        document.Undo();
        document.Undo();
        document.MarkSaved(document.CaptureSavePoint());
        Edit(document, TextEdit.Insert(0, "3"));
        document.MarkSaved(document.CaptureSavePoint());

        CollectionAssert.AreEqual(new[] { true, false, true, false }, transitions);
    }

    [TestMethod]
    public void IsDirty_SurvivesHistoryEvictionAfterSave()
    {
        var document = new Document(TextBuffer.FromText(string.Empty), DocumentFormat.Default, undoLimitBytes: 256);
        for (var i = 0; i < 20; i++)
        {
            Edit(document, TextEdit.Insert(0, "xx"));
        }

        document.MarkSaved(document.CaptureSavePoint());
        Edit(document, TextEdit.Insert(0, "y"));

        Assert.IsTrue(document.IsDirty);
        document.Undo();
        Assert.IsFalse(document.IsDirty);
    }

    private static void Edit(Document document, params TextEdit[] edits) =>
        Assert.IsTrue(document.ApplyEdits(document.Version, edits).IsSuccess);

    private static Document NewDocument(string text) => new(TextBuffer.FromText(text), DocumentFormat.Default);
}
