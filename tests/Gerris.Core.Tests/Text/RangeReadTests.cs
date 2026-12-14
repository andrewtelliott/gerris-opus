using System.Text;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Text;

/// <summary>G-037: range reads are exact at every boundary and cost memory proportional to the slice only.</summary>
[TestClass]
public sealed class RangeReadTests
{
    [TestMethod]
    public void GetText_EveryRangeOfSmallEditedDocument_MatchesReference()
    {
        var buffer = TextBuffer.FromText("hello world");
        buffer.Insert(5, ",");
        buffer.Insert(0, "> ");
        buffer.Delete(8, 1);
        var reference = buffer.Snapshot.GetText();
        Assert.AreEqual("> hello,world", reference);

        for (var start = 0; start <= reference.Length; start++)
        {
            for (var length = 0; start + length <= reference.Length; length++)
            {
                var expected = reference.Substring(start, length);
                Assert.AreEqual(expected, buffer.Snapshot.GetText(start, length));
                Assert.AreEqual(expected, string.Concat(buffer.Snapshot.EnumerateSegments(start, length).Select(m => m.ToString())));
            }
        }
    }

    [TestMethod]
    public void GetText_AcrossLoadChunkBoundaries_ReturnsExactSlices()
    {
        var text = string.Concat(Enumerable.Range(0, 200_000).Select(i => (char)('a' + (i % 26))));
        var snapshot = TextBuffer.FromText(text).Snapshot;
        int[] starts = [0, TextBuffer.LoadChunkChars - 3, TextBuffer.LoadChunkChars, 2 * TextBuffer.LoadChunkChars - 1, text.Length - 5];

        foreach (var start in starts)
        {
            var length = Math.Min(10, text.Length - start);
            Assert.AreEqual(text.Substring(start, length), snapshot.GetText(start, length), $"start {start}");
        }

        Assert.AreEqual(text.Substring(TextBuffer.LoadChunkChars - 2, 4), snapshot.GetText(TextRange.FromStartLength(TextBuffer.LoadChunkChars - 2, 4)));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    [DataRow(6)]
    public void GetText_EmptyRangeAtAnyValidOffset_IsEmpty(int offset)
    {
        var snapshot = TextBuffer.FromText("abcdef").Snapshot;

        Assert.AreEqual(string.Empty, snapshot.GetText(offset, 0));
        Assert.IsFalse(snapshot.EnumerateSegments(offset, 0).Any());
    }

    [TestMethod]
    [DataRow(-1, 1)]
    [DataRow(7, 0)]
    [DataRow(4, 3)]
    [DataRow(0, -1)]
    public void GetText_RangeOutsideDocument_Throws(int start, int length)
    {
        var snapshot = TextBuffer.FromText("abcdef").Snapshot;

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => snapshot.GetText(start, length));
    }

    [TestMethod]
    public void GetText_SameSliceFromSmallAndHugeDocument_AllocatesProportionalToSliceNotDocument()
    {
        var small = TextBuffer.FromText(new string('s', 1 << 20)).Snapshot;                 // 1 Mi chars
        var huge = TextBuffer.FromText(BuildText(50 << 20)).Snapshot;                         // 50 Mi chars, many chunks
        const int slice = 4096;
        small.GetText(1000, slice);
        huge.GetText(1000, slice);

        var smallBytes = AllocatedBy(() => small.GetText(small.Length / 2, slice));
        var hugeBytes = AllocatedBy(() => huge.GetText(huge.Length / 2, slice));

        // A 4,096-char string is ~8 KB; nothing proportional to the 100 MB document may be allocated.
        Assert.IsLessThan(16 * 1024, smallBytes);
        Assert.IsLessThan(16 * 1024, hugeBytes);
        Assert.IsLessThan(2048, Math.Abs(hugeBytes - smallBytes), $"small {smallBytes} B vs huge {hugeBytes} B");
    }

    private static long AllocatedBy(Action action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static string BuildText(int length) =>
        string.Create(length, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = i % 64 == 63 ? '\n' : (char)('a' + (i % 26));
            }
        });
}
