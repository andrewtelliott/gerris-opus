using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-040: undo history bounded by a configurable byte cap.</summary>
[TestClass]
public sealed class UndoLimitTests
{
    [TestMethod]
    public void ApplyEdits_BeyondCap_EvictsOldestKeepsNewestUndoableAndNeverExceedsCap()
    {
        const long cap = 4096;
        var document = new Document(TextBuffer.FromText(string.Empty), DocumentFormat.Default, undoLimitBytes: cap);
        var states = new List<string> { string.Empty };

        for (var i = 0; i < 100; i++)
        {
            Assert.IsTrue(document.ApplyEdits(document.Version, [TextEdit.Insert(document.Snapshot.Length, new string((char)('a' + (i % 26)), 50))]).IsSuccess);
            states.Add(document.Snapshot.GetText());
            Assert.IsLessThanOrEqualTo(cap, document.HistoryBytes, $"cap exceeded after edit {i}");
        }

        var depth = document.UndoDepth;
        Assert.IsGreaterThan(0, depth);
        Assert.IsLessThan(100, depth, "Oldest steps must have been evicted.");
        for (var step = 1; step <= depth; step++)
        {
            Assert.IsTrue(document.Undo().IsSuccess);
            Assert.AreEqual(states[^(step + 1)], document.Snapshot.GetText(), $"newest step {step} must still undo correctly");
        }

        Assert.AreEqual(ErrorCodes.InvalidState, document.Undo().Error!.Code, "Evicted steps are no longer undoable.");
        Assert.AreEqual(states[100 - depth], document.Snapshot.GetText());
    }

    [TestMethod]
    public void ApplyEdits_SingleEditLargerThanCap_ClearsHistoryAndIsNotUndoable()
    {
        var document = new Document(TextBuffer.FromText("start"), DocumentFormat.Default, undoLimitBytes: 1024);
        document.ApplyEdits(document.Version, [TextEdit.Insert(5, " small")]);
        Assert.IsTrue(document.CanUndo);

        document.ApplyEdits(document.Version, [TextEdit.Insert(0, new string('x', 2000))]);

        Assert.IsFalse(document.CanUndo, "Older inverses no longer line up with the text, so history must be cleared.");
        Assert.AreEqual(0, document.HistoryBytes);
        Assert.AreEqual(2005 + 6, document.Snapshot.Length);
    }

    [TestMethod]
    public void UndoRedo_TransfersBetweenStacks_KeepAccountingConsistent()
    {
        var document = new Document(TextBuffer.FromText(string.Empty), DocumentFormat.Default, undoLimitBytes: 1 << 20);
        for (var i = 0; i < 10; i++)
        {
            document.ApplyEdits(document.Version, [TextEdit.Insert(0, "12345")]);
        }

        var full = document.HistoryBytes;
        document.Undo();
        document.Undo();
        Assert.AreEqual(full, document.HistoryBytes, "Undo moves bytes to redo; total unchanged.");
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "z")]);
        Assert.IsLessThan(full, document.HistoryBytes, "A new edit drops redo history bytes.");
        Assert.IsFalse(document.CanRedo);
    }

    [TestMethod]
    public void Constructor_ZeroCap_DisablesHistoryEntirely()
    {
        var document = new Document(TextBuffer.FromText("a"), DocumentFormat.Default, undoLimitBytes: 0);

        document.ApplyEdits(document.Version, [TextEdit.Insert(1, "b")]);

        Assert.IsFalse(document.CanUndo);
        Assert.AreEqual(0, document.HistoryBytes);
    }
}
