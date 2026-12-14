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

    [TestMethod]
    [DataRow("abcd", "0-2=|2-4=", DisplayName = "two touching deletions")]
    [DataRow("abcdefgh", "1-3=|3-4=|4-7=", DisplayName = "three touching deletions")]
    [DataRow("abcdefgh", "0-1=X|1-3=|3-5=|5-6=YY|6-7=|7-8=", DisplayName = "touching deletions mixed with replacements")]
    [DataRow("abcdefgh", "0-2=|2-2=|2-4=|4-4=ins|4-6=", DisplayName = "deletions touching an empty edit and an insertion")]
    public void UndoRedo_BatchOfAdjacentDeletions_RoundTripsExactlyWithCorrectDirtyState(string text, string batch)
    {
        var document = NewDocument(text);
        var edits = batch.Split('|').Select(Parse).ToArray();
        var expected = Expected(text, edits);
        Apply(document, edits);
        Assert.AreEqual(expected, document.Snapshot.GetText());

        for (var round = 0; round < 2; round++)
        {
            var undone = document.Undo();
            Assert.IsTrue(undone.IsSuccess, undone.Error?.ToString());
            Assert.AreEqual(text, document.Snapshot.GetText());
            Assert.IsFalse(document.IsDirty, "Undoing back to the loaded text is clean.");
            Assert.IsFalse(document.CanUndo);

            var redone = document.Redo();
            Assert.IsTrue(redone.IsSuccess, redone.Error?.ToString());
            Assert.AreEqual(expected, document.Snapshot.GetText());
            Assert.IsTrue(document.IsDirty);
            Assert.IsFalse(document.CanRedo);
        }
    }

    [TestMethod]
    public void UndoRedo_RandomMultiEditBatchesWithTouchingDeletions_ReplayEveryState()
    {
        var random = new Random(39);
        var document = NewDocument("the quick brown fox\r\njumps over the lazy dog\n");
        var states = new List<string> { document.Snapshot.GetText() };
        for (var round = 0; round < 400; round++)
        {
            var text = document.Snapshot.GetText();
            var edits = new List<TextEdit>();
            var position = 0;
            var lastWasInsert = false;
            while (edits.Count < 8)
            {
                // Gap 0 makes the next edit touch the previous one (the adjacent-deletion case).
                var start = position + (random.Next(3) == 0 ? random.Next(1, 4) : 0);
                if (start > text.Length)
                {
                    break;
                }

                var length = Math.Min(random.Next(0, 4), text.Length - start);
                if (length == 0 && lastWasInsert && start == position)
                {
                    start++; // two insertions at one offset are rejected by design
                    if (start > text.Length)
                    {
                        break;
                    }
                }

                edits.Add(TextEdit.Replace(start, length, random.Next(2) == 0 ? string.Empty : "xy\n😀"[..random.Next(1, 4)]));
                lastWasInsert = length == 0;
                position = start + length;
            }

            var applied = document.ApplyEdits(document.Version, edits);
            Assert.IsTrue(applied.IsSuccess, $"round {round}: {applied.Error}");
            Assert.AreEqual(Expected(text, edits), document.Snapshot.GetText(), $"round {round}");
            if (applied.Value.Edits.Count > 0)
            {
                states.Add(document.Snapshot.GetText());
            }
        }

        Assert.IsGreaterThan(300, states.Count);
        for (var i = states.Count - 2; i >= 0; i--)
        {
            var undone = document.Undo();
            Assert.IsTrue(undone.IsSuccess, $"undo to state {i}: {undone.Error}");
            Assert.AreEqual(states[i], document.Snapshot.GetText(), $"undo to state {i}");
        }

        Assert.IsFalse(document.CanUndo);
        Assert.IsFalse(document.IsDirty);
        for (var i = 1; i < states.Count; i++)
        {
            var redone = document.Redo();
            Assert.IsTrue(redone.IsSuccess, $"redo to state {i}: {redone.Error}");
            Assert.AreEqual(states[i], document.Snapshot.GetText(), $"redo to state {i}");
        }
    }

    /// <summary>"start-end=text".</summary>
    private static TextEdit Parse(string edit)
    {
        var parts = edit.Split('=', 2);
        var bounds = parts[0].Split('-');
        return new TextEdit(TextRange.FromBounds(int.Parse(bounds[0], System.Globalization.CultureInfo.InvariantCulture), int.Parse(bounds[1], System.Globalization.CultureInfo.InvariantCulture)), parts[1]);
    }

    /// <summary>Reference implementation: sorted, non-overlapping edits applied from last to first.</summary>
    private static string Expected(string text, IReadOnlyList<TextEdit> edits)
    {
        var builder = new StringBuilder(text);
        for (var i = edits.Count - 1; i >= 0; i--)
        {
            builder.Remove(edits[i].Range.Start, edits[i].Range.Length).Insert(edits[i].Range.Start, edits[i].NewText);
        }

        return builder.ToString();
    }

    private static void Apply(Document document, params TextEdit[] edits) =>
        Assert.IsTrue(document.ApplyEdits(document.Version, edits).IsSuccess);

    private static Document NewDocument(string text) => new(TextBuffer.FromText(text), DocumentFormat.Default);
}
