using System.Text;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Text;

/// <summary>G-030: the piece-tree buffer matches a string reference for insert, delete and replace.</summary>
[TestClass]
public sealed class TextBufferTests
{
    private static readonly string[] Fragments =
    [
        "a", "bc", "def", " ", "\n", "\r", "\r\n", "\n\n", "😀", "é", "e\u0301", "水黽", "\t", "}", "public void M() { }",
    ];

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    public void RandomInsertDeleteReplace_MatchesStringReference(int seed)
    {
        var random = new Random(seed);
        var initial = RandomText(random, random.Next(0, 3) switch { 0 => 0, 1 => 500, _ => 150_000 });
        var reference = new StringBuilder(initial);
        var buffer = TextBuffer.FromText(initial);

        for (var step = 0; step < 4000; step++)
        {
            var operation = random.Next(4);
            if (operation <= 1 || reference.Length == 0)
            {
                var offset = random.Next(reference.Length + 1);
                var text = random.Next(400) == 0 ? RandomText(random, 70_000) : RandomText(random, random.Next(1, 12));
                reference.Insert(offset, text);
                buffer.Insert(offset, text);
            }
            else if (operation == 2)
            {
                var start = random.Next(reference.Length);
                var length = Math.Min(random.Next(1, 30), reference.Length - start);
                reference.Remove(start, length);
                buffer.Delete(start, length);
            }
            else
            {
                var start = random.Next(reference.Length);
                var length = Math.Min(random.Next(0, 30), reference.Length - start);
                var text = RandomText(random, random.Next(0, 12));
                reference.Remove(start, length).Insert(start, text);
                buffer.Replace(start, length, text);
            }

            if (step % 200 == 0)
            {
                Assert.AreEqual(reference.Length, buffer.Length, $"seed {seed} step {step}");
                Assert.AreEqual(reference.ToString(), buffer.Snapshot.GetText(), $"seed {seed} step {step}");
            }
        }

        Assert.AreEqual(reference.ToString(), buffer.Snapshot.GetText());
    }

    [TestMethod]
    public void EmptyBuffer_InsertDeleteAndNoOps_Behave()
    {
        var buffer = new TextBuffer();
        Assert.AreEqual(0, buffer.Length);
        Assert.AreEqual(string.Empty, buffer.Snapshot.GetText());

        buffer.Delete(0, 0);
        buffer.Insert(0, string.Empty);
        buffer.Insert(0, "abc");
        buffer.Insert(3, "def");
        buffer.Insert(0, ">");

        Assert.AreEqual(">abcdef", buffer.Snapshot.GetText());
        buffer.Delete(0, buffer.Length);
        Assert.AreEqual(string.Empty, buffer.Snapshot.GetText());
        Assert.AreEqual(0, buffer.PieceCount);
    }

    [TestMethod]
    public void Replace_WholeDocumentAndRangesSpanningLoadChunks_MatchesReference()
    {
        var original = string.Concat(Enumerable.Range(0, 30_000).Select(i => $"{i % 10}"));
        original = original + original + original + original + original; // 150k chars: three load chunks
        var buffer = TextBuffer.FromText(original);
        var reference = new StringBuilder(original);

        buffer.Replace(65_000, 2_000, "[spanning]");
        reference.Remove(65_000, 2_000).Insert(65_000, "[spanning]");
        Assert.AreEqual(reference.ToString(), buffer.Snapshot.GetText());

        buffer.Replace(0, buffer.Length, "fresh");
        Assert.AreEqual("fresh", buffer.Snapshot.GetText());
    }

    [TestMethod]
    [DataRow(-1, 0)]
    [DataRow(4, 0)]
    [DataRow(2, 2)]
    [DataRow(0, -1)]
    public void Replace_OutOfRange_ThrowsAndLeavesBufferUnchanged(int offset, int length)
    {
        var buffer = TextBuffer.FromText("abc");

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => buffer.Replace(offset, length, "x"));
        Assert.AreEqual("abc", buffer.Snapshot.GetText());
    }

    [TestMethod]
    public void Load_CrlfStraddlingLoadChunkBoundary_EqualsFromTextAndKeepsPairTogether()
    {
        var text = new string('x', TextBuffer.LoadChunkChars - 1) + "\r\n" + new string('y', 1000) + "\r\nend";

        var loaded = TextBuffer.Load(new StringReader(text));
        var built = TextBuffer.FromText(text);

        Assert.AreEqual(text, loaded.Snapshot.GetText());
        Assert.AreEqual(text, built.Snapshot.GetText());
        Assert.AreEqual(3, loaded.Snapshot.LineCount);
    }

    [TestMethod]
    public void SequentialTyping_TenThousandChars_MatchesReferenceWithoutFragmenting()
    {
        var buffer = TextBuffer.FromText("head\ntail");
        var reference = new StringBuilder("head\ntail");
        var caret = 5;

        for (var i = 0; i < 10_000; i++)
        {
            var c = (char)('a' + (i % 26));
            buffer.Insert(caret, c.ToString());
            reference.Insert(caret, c);
            caret++;
        }

        Assert.AreEqual(reference.ToString(), buffer.Snapshot.GetText());
        Assert.IsLessThanOrEqualTo(4, buffer.PieceCount, "Consecutive typing must extend one piece, not add a piece per keystroke.");
    }

    private static string RandomText(Random random, int length)
    {
        var builder = new StringBuilder(length + 32);
        while (builder.Length < length)
        {
            builder.Append(Fragments[random.Next(Fragments.Length)]);
        }

        return builder.ToString(0, length);
    }
}
