using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-039: undo/redo of edit batches; versions only ever move forward.</summary>
[TestClass]
public sealed class UndoRedoTests
{
    [TestMethod]
    public void UndoThenRedo_MultiEditBatch_RestoresEachTextExactly()
    {
        var document = NewDocument("alpha beta gamma");
        Apply(document, TextEdit.Replace(0, 5, "ALPHA"), TextEdit.Delete(5, 5), TextEdit.Insert(16, "!"));
        Assert.AreEqual("ALPHA gamma!", document.Snapshot.GetText());

        Assert.IsTrue(document.Undo().IsSuccess);
        Assert.AreEqual("alpha beta gamma", document.Snapshot.GetText());
        Assert.IsTrue(document.Redo().IsSuccess);
        Assert.AreEqual("ALPHA gamma!", document.Snapshot.GetText());
    }

    [TestMethod]
    public void UndoRedo_EachStep_CreatesNewHigherVersionNeverRollingBack()
    {
        var document = NewDocument("x");
        var versions = new List<long> { document.Version.Value };
        Apply(document, TextEdit.Insert(1, "y"));
        versions.Add(document.Version.Value);
        document.Undo();
        versions.Add(document.Version.Value);
        document.Redo();
        versions.Add(document.Version.Value);
        document.Undo();
        versions.Add(document.Version.Value);

        CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4, 5 }, versions);
        Assert.AreEqual("x", document.Snapshot.GetText());
    }

    [TestMethod]
    public void ApplyEdits_AfterUndo_InvalidatesRedo()
    {
        var document = NewDocument(string.Empty);
        Apply(document, TextEdit.Insert(0, "one"));
        Apply(document, TextEdit.Insert(3, " two"));
        document.Undo();
        Assert.IsTrue(document.CanRedo);

        Apply(document, TextEdit.Insert(3, " three"));

        Assert.IsFalse(document.CanRedo);
        Assert.AreEqual(ErrorCodes.InvalidState, document.Redo().Error!.Code);
        Assert.AreEqual("one three", document.Snapshot.GetText());
    }

    [TestMethod]
    public void Undo_AllTheWayBackThenRedoAll_ReplaysEveryStateInOrder()
    {
        var random = new Random(5);
        var document = NewDocument("seed");
        var states = new List<string> { document.Snapshot.GetText() };
        for (var i = 0; i < 300; i++)
        {
            var text = document.Snapshot.GetText();
            var start = random.Next(text.Length + 1);
            var length = Math.Min(random.Next(0, 4), text.Length - start);
            Apply(document, TextEdit.Replace(start, length, i % 3 == 0 ? "\r\n" : "ab😀"[..random.Next(1, 4)]));
            states.Add(document.Snapshot.GetText());
        }

        for (var i = states.Count - 2; i >= 0; i--)
        {
            Assert.IsTrue(document.Undo().IsSuccess);
            Assert.AreEqual(states[i], document.Snapshot.GetText(), $"undo to state {i}");
        }

        Assert.IsFalse(document.CanUndo);
        for (var i = 1; i < states.Count; i++)
        {
            Assert.IsTrue(document.Redo().IsSuccess);
            Assert.AreEqual(states[i], document.Snapshot.GetText(), $"redo to state {i}");
        }
    }

    [TestMethod]
    public void Undo_RaisesChangeWithUndoReasonAndInverseEdits()
    {
        var document = NewDocument("hello");
        Apply(document, TextEdit.Replace(0, 1, "J"));
        DocumentChange? observed = null;
        document.Changed += c => observed = c;

        document.Undo();

        Assert.AreEqual(ChangeReason.Undo, observed!.Reason);
        Assert.AreEqual(TextEdit.Replace(0, 1, "h"), observed.Edits.Single());
    }

    [TestMethod]
    public void UndoRedo_WithNothingRecorded_ReturnInvalidState()
    {
        var document = NewDocument("abc");

        Assert.AreEqual(ErrorCodes.InvalidState, document.Undo().Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidState, document.Redo().Error!.Code);
        Assert.AreEqual(1, document.Version.Value);
    }

    private static void Apply(Document document, params TextEdit[] edits) =>
        Assert.IsTrue(document.ApplyEdits(document.Version, edits).IsSuccess);

    private static Document NewDocument(string text) => new(TextBuffer.FromText(text), DocumentFormat.Default);
}
