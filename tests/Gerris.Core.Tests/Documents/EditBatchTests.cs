using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-038: atomic, version-checked edit batches.</summary>
[TestClass]
public sealed class EditBatchTests
{
    [TestMethod]
    public void ApplyEdits_ValidUnsortedBatch_AppliesAllAsOneVersionWithOneChangeEvent()
    {
        var document = NewDocument("The quick brown fox");
        var changes = new List<DocumentChange>();
        document.Changed += changes.Add;

        var result = document.ApplyEdits(DocumentVersion.Initial,
        [
            TextEdit.Replace(16, 3, "cat"),   // fox -> cat
            TextEdit.Insert(0, ">> "),
            TextEdit.Delete(4, 6),            // "quick "
        ]);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(">> The brown cat", document.Snapshot.GetText());
        Assert.AreEqual(2, document.Version.Value);
        Assert.HasCount(1, changes);
        Assert.AreEqual((1L, 2L), (changes[0].OldVersion.Value, changes[0].NewVersion.Value));
        CollectionAssert.AreEqual(new[] { 0, 4, 16 }, changes[0].Edits.Select(e => e.Range.Start).ToArray(), "Edits are reported sorted in old coordinates.");
    }

    [TestMethod]
    public void ApplyEdits_StaleVersion_FailsWithoutChangesOrEvents()
    {
        var document = NewDocument("abc");
        document.ApplyEdits(DocumentVersion.Initial, [TextEdit.Insert(3, "d")]);
        var raised = false;
        document.Changed += _ => raised = true;

        var stale = document.ApplyEdits(DocumentVersion.Initial, [TextEdit.Insert(0, "X")]);

        Assert.AreEqual(ErrorCodes.StaleVersion, stale.Error!.Code);
        Assert.AreEqual("2", stale.Error.Details!["actual"]);
        Assert.AreEqual("abcd", document.Snapshot.GetText());
        Assert.AreEqual(2, document.Version.Value);
        Assert.IsFalse(raised);
    }

    [TestMethod]
    [DataRow(0, 3, 2, 3, DisplayName = "overlapping replacements")]
    [DataRow(1, 0, 1, 0, DisplayName = "two inserts at one position")]
    [DataRow(0, 4, 2, 0, DisplayName = "insert inside a replaced range")]
    [DataRow(0, 1, 5, 2, DisplayName = "second range past the end")]
    public void ApplyEdits_OverlappingOrOutOfRange_FailsAtomically(int start1, int length1, int start2, int length2)
    {
        var document = NewDocument("abcdef");

        var result = document.ApplyEdits(DocumentVersion.Initial, [TextEdit.Replace(start1, length1, "1"), TextEdit.Replace(start2, length2, "2")]);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual("abcdef", document.Snapshot.GetText(), "Nothing may be applied when any edit is invalid.");
        Assert.AreEqual(1, document.Version.Value);
    }

    [TestMethod]
    public void ApplyEdits_AdjacentRangesAndInsertBeforeReplace_AreAllowedAndOrdered()
    {
        var document = NewDocument("abcdef");

        var result = document.ApplyEdits(DocumentVersion.Initial,
        [
            TextEdit.Replace(2, 2, "CD"),
            TextEdit.Replace(0, 2, "AB"),
            TextEdit.Insert(2, "|"),
            TextEdit.Insert(6, "!"),
        ]);

        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        Assert.AreEqual("AB|CDef!", document.Snapshot.GetText());
    }

    [TestMethod]
    public void ApplyEdits_EmptyBatch_SucceedsWithoutNewVersion()
    {
        var document = NewDocument("abc");

        var result = document.ApplyEdits(DocumentVersion.Initial, []);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(1, document.Version.Value);
    }

    [TestMethod]
    public void ApplyEdits_ConcurrentBatchesAgainstSameVersion_ExactlyOneWins()
    {
        var document = NewDocument("x");
        var results = new OperationResult<DocumentChange>[32];

        Parallel.For(0, results.Length, i => results[i] = document.ApplyEdits(DocumentVersion.Initial, [TextEdit.Insert(0, i.ToString("00", System.Globalization.CultureInfo.InvariantCulture))]));

        Assert.AreEqual(1, results.Count(r => r.IsSuccess));
        Assert.AreEqual(31, results.Count(r => !r.IsSuccess && r.Error.Code == ErrorCodes.StaleVersion));
        Assert.AreEqual(3, document.Snapshot.Length);
        Assert.AreEqual(2, document.Version.Value);
    }

    [TestMethod]
    public void Changed_SequentialCommits_ArriveInVersionOrder()
    {
        var document = NewDocument(string.Empty);
        var versions = new List<long>();
        document.Changed += c => versions.Add(c.NewVersion.Value);

        Parallel.For(0, 200, _ =>
        {
            while (true)
            {
                var (version, snapshot) = document.Current;
                if (document.ApplyEdits(version, [TextEdit.Insert(snapshot.Length, "a")]).IsSuccess)
                {
                    return;
                }
            }
        });

        CollectionAssert.AreEqual(Enumerable.Range(2, 200).Select(v => (long)v).ToList(), versions);
        Assert.AreEqual(200, document.Snapshot.Length);
    }

    private static Document NewDocument(string text) => new(TextBuffer.FromText(text), DocumentFormat.Default);
}
