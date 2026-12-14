using System.Text;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Text;

/// <summary>G-031: line starts and offset→line mapping match a reference after randomized edits.</summary>
[TestClass]
public sealed class LineIndexTests
{
    private static readonly string[] Fragments = ["\n", "\r", "\r\n", "\n\n", "\r\r", "x", "yz", "", "😀", "\n\r", "line"];

    [TestMethod]
    [DataRow(11)]
    [DataRow(12)]
    [DataRow(13)]
    [DataRow(14)]
    [DataRow(15)]
    [DataRow(16)]
    public void RandomEdits_LineStartsAndOffsetMappingMatchReference(int seed)
    {
        var random = new Random(seed);
        var reference = new StringBuilder();
        var buffer = new TextBuffer();

        for (var step = 0; step < 3000; step++)
        {
            if (reference.Length > 0 && random.Next(4) == 0)
            {
                var start = random.Next(reference.Length);
                var length = Math.Min(random.Next(1, 6), reference.Length - start);
                reference.Remove(start, length);
                buffer.Delete(start, length);
            }
            else
            {
                var offset = random.Next(reference.Length + 1);
                var text = Fragments[random.Next(Fragments.Length)];
                reference.Insert(offset, text);
                buffer.Insert(offset, text);
            }

            if (step % 150 == 0 || step == 2999)
            {
                AssertMatchesReference(reference.ToString(), buffer.Snapshot, $"seed {seed} step {step}");
            }
        }
    }

    [TestMethod]
    public void CrAndLfJoinedAcrossPieces_CountAsOneBreakAndSplitBackIntoTwo()
    {
        var buffer = TextBuffer.FromText("a\nb");
        buffer.Insert(1, "\r");        // "a\r\nb": CR in its own piece directly before the original LF
        AssertMatchesReference("a\r\nb", buffer.Snapshot, "joined");
        Assert.AreEqual(2, buffer.Snapshot.LineCount);

        buffer.Insert(2, "z");         // "a\rz\nb": the pair separates into two breaks
        AssertMatchesReference("a\rz\nb", buffer.Snapshot, "split");
        Assert.AreEqual(3, buffer.Snapshot.LineCount);
    }

    [TestMethod]
    [DataRow("", 1)]
    [DataRow("\n", 2)]
    [DataRow("\r", 2)]
    [DataRow("\r\n", 2)]
    [DataRow("a\r\n\r\nb", 3)]
    [DataRow("\n\n\n", 4)]
    [DataRow("no newline", 1)]
    [DataRow("trailing\r", 2)]
    public void LineCount_EmptyLinesAndTrailingBreaks_FollowLspSemantics(string text, int expected)
    {
        var snapshot = TextBuffer.FromText(text).Snapshot;

        Assert.AreEqual(expected, snapshot.LineCount);
        AssertMatchesReference(text, snapshot, text);
    }

    [TestMethod]
    public void GetLine_MixedTerminators_ReportsContentLengthAndBreakLength()
    {
        var snapshot = TextBuffer.FromText("one\r\ntwo\nthree\rfour").Snapshot;

        Assert.AreEqual((0, 3, 2), snapshot.GetLine(0));
        Assert.AreEqual((5, 3, 1), snapshot.GetLine(1));
        Assert.AreEqual((9, 5, 1), snapshot.GetLine(2));
        Assert.AreEqual((15, 4, 0), snapshot.GetLine(3));
    }

    [TestMethod]
    public void LargeMultiChunkDocument_RandomLineLookupsMatchReference()
    {
        var builder = new StringBuilder();
        var random = new Random(99);
        for (var i = 0; i < 40_000; i++)
        {
            builder.Append(new string('c', random.Next(0, 12))).Append(random.Next(3) switch { 0 => "\n", 1 => "\r\n", _ => "\r" });
        }

        var text = builder.ToString();
        var snapshot = TextBuffer.Load(new StringReader(text)).Snapshot;
        var starts = ReferenceLineStarts(text);

        Assert.AreEqual(starts.Count, snapshot.LineCount);
        for (var i = 0; i < 2000; i++)
        {
            var line = random.Next(starts.Count);
            Assert.AreEqual(starts[line], snapshot.GetLineStart(line));
            var offset = random.Next(text.Length + 1);
            Assert.AreEqual(ReferenceLineOf(starts, offset), snapshot.GetLineIndex(offset));
        }
    }

    [TestMethod]
    public void GetLineStart_OutOfRange_Throws()
    {
        var snapshot = TextBuffer.FromText("a\nb").Snapshot;

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => snapshot.GetLineStart(2));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => snapshot.GetLineStart(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => snapshot.GetLineIndex(4));
    }

    private static void AssertMatchesReference(string text, TextSnapshot snapshot, string context)
    {
        var starts = ReferenceLineStarts(text);
        Assert.AreEqual(starts.Count, snapshot.LineCount, context);
        for (var line = 0; line < starts.Count; line++)
        {
            Assert.AreEqual(starts[line], snapshot.GetLineStart(line), $"{context}: start of line {line}");
        }

        for (var offset = 0; offset <= text.Length; offset++)
        {
            Assert.AreEqual(ReferenceLineOf(starts, offset), snapshot.GetLineIndex(offset), $"{context}: line of offset {offset}");
        }
    }

    /// <summary>LSP line semantics: LF, CRLF and lone CR each end a line.</summary>
    private static List<int> ReferenceLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n')))
            {
                starts.Add(i + 1);
            }
        }

        return starts;
    }

    private static int ReferenceLineOf(List<int> starts, int offset)
    {
        var index = starts.BinarySearch(offset);
        return index >= 0 ? index : ~index - 1;
    }
}
