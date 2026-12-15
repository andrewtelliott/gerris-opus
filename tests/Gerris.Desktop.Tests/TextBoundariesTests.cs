using Gerris.Core.Text;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>G-069: valid caret positions are grapheme-cluster boundaries, wherever the text is cut into pieces.</summary>
[TestClass]
public sealed class TextBoundariesTests
{
    private const string Grinning = "\uD83D\uDE00";
    private const string Family = "\uD83D\uDC68\u200D\uD83D\uDC69\u200D\uD83D\uDC67";
    private const string GermanFlag = "\uD83C\uDDE9\uD83C\uDDEA";
    private const string FrenchFlag = "\uD83C\uDDEB\uD83C\uDDF7";

    [TestMethod]
    [DataRow("", new[] { 0 }, DisplayName = "empty text")]
    [DataRow("a\tb", new[] { 0, 1, 2, 3 }, DisplayName = "ASCII")]
    [DataRow("a" + Grinning + "b", new[] { 0, 1, 3, 4 }, DisplayName = "surrogate pair")]
    [DataRow("x\r\ny", new[] { 0, 1, 3, 4 }, DisplayName = "CR LF is one stop")]
    [DataRow("\r\r\n\n", new[] { 0, 1, 3, 4 }, DisplayName = "lone CR, CR LF, lone LF")]
    [DataRow("e\u0301a", new[] { 0, 2, 3 }, DisplayName = "combining mark")]
    [DataRow(Family + "!", new[] { 0, 8, 9 }, DisplayName = "emoji joined by ZWJ")]
    [DataRow(GermanFlag + FrenchFlag, new[] { 0, 4, 8 }, DisplayName = "regional-indicator pairs")]
    [DataRow("\u65E5\u672C\u8A9E", new[] { 0, 1, 2, 3 }, DisplayName = "CJK")]
    public void Boundaries_AreGraphemeClusterBoundaries(string text, int[] expected)
    {
        AssertBoundaries(text, expected);
    }

    [TestMethod]
    public void Boundaries_LoneSurrogates_AreTheirOwnStops()
    {
        // Lone surrogates cannot be written as attribute arguments.
        AssertBoundaries("a" + '\uD83D' + "b", [0, 1, 2, 3]);
        AssertBoundaries(new string(new[] { '\uDE00', '\uD83D' }), [0, 1, 2]);
    }

    [TestMethod]
    public void Boundaries_VeryLongCombiningSequence_StaysOneCluster()
    {
        // Longer than every fixed look-ahead: one base letter with 600 combining marks.
        var text = "a" + new string('\u0301', 600) + "b";

        AssertBoundaries(text, [0, 601, 602]);
    }

    private static void AssertBoundaries(string text, int[] expected)
    {
        foreach (var snapshot in new[] { Marked.Snapshot(text), Marked.FragmentedSnapshot(text) })
        {
            Assert.AreEqual(text, snapshot.GetText());

            var forward = new List<int> { 0 };
            while (forward[^1] < snapshot.Length)
            {
                forward.Add(TextBoundaries.Next(snapshot, forward[^1]));
            }

            var backward = new List<int> { snapshot.Length };
            while (backward[^1] > 0)
            {
                backward.Add(TextBoundaries.Previous(snapshot, backward[^1]));
            }

            backward.Reverse();
            CollectionAssert.AreEqual(expected, forward, "stepping right");
            CollectionAssert.AreEqual(expected, backward, "stepping left");

            for (var offset = 0; offset <= snapshot.Length; offset++)
            {
                var isStop = Array.IndexOf(expected, offset) >= 0;
                Assert.AreEqual(isStop, TextBoundaries.IsBoundary(snapshot, offset), $"IsBoundary({offset})");
                Assert.AreEqual(expected.Last(stop => stop <= offset), TextBoundaries.Snap(snapshot, offset), $"Snap({offset})");
                Assert.AreEqual(expected.FirstOrDefault(stop => stop > offset, snapshot.Length), TextBoundaries.Next(snapshot, offset), $"Next({offset})");
                Assert.AreEqual(expected.LastOrDefault(stop => stop < offset, 0), TextBoundaries.Previous(snapshot, offset), $"Previous({offset})");
            }

            Assert.AreEqual(snapshot.Length, TextBoundaries.Snap(snapshot, snapshot.Length + 5));
            Assert.AreEqual(0, TextBoundaries.Snap(snapshot, -3));
            Assert.IsFalse(TextBoundaries.IsBoundary(snapshot, snapshot.Length + 1));
            Assert.IsFalse(TextBoundaries.IsBoundary(snapshot, -1));
        }
    }
}
