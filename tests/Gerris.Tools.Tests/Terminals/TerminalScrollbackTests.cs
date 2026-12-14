using Gerris.Core.Results;
using Gerris.Tools.Terminals;

namespace Gerris.Tools.Tests.Terminals;

/// <summary>G-196: bounded scrollback appends output as sequenced lines and evicts the oldest under its caps.</summary>
[TestClass]
public sealed class TerminalScrollbackTests
{
    [TestMethod]
    public void Append_OutputInFragments_BecomesSequencedLinesWithGrowingOpenTail()
    {
        var scrollback = new TerminalScrollback(maxBytes: 4096, maxLines: 100);

        scrollback.Append("one\r\ntwo\npar");
        var early = ReadAll(scrollback);
        scrollback.Append("tial\r");
        scrollback.Append("\n\nlast");
        var late = ReadAll(scrollback);

        CollectionAssert.AreEqual(
            new[] { Line(1, "one", TerminalLineEnd.Newline), Line(2, "two", TerminalLineEnd.Newline), Line(3, "par", TerminalLineEnd.Open) },
            early.Lines.ToArray());
        CollectionAssert.AreEqual(
            new[]
            {
                Line(1, "one", TerminalLineEnd.Newline), Line(2, "two", TerminalLineEnd.Newline), Line(3, "partial", TerminalLineEnd.Newline),
                Line(4, "", TerminalLineEnd.Newline), Line(5, "last", TerminalLineEnd.Open),
            },
            late.Lines.ToArray());
        Assert.AreEqual(5, scrollback.Latest);
        Assert.AreEqual("onetwopartiallast".Length, scrollback.RetainedBytes);
    }

    [TestMethod]
    public void Append_BeyondLineCap_EvictsOldestLinesAndCountsThem()
    {
        var scrollback = new TerminalScrollback(maxBytes: 4096, maxLines: 3);

        scrollback.Append("l1\nl2\nl3\nl4\nl5\n");
        var page = ReadAll(scrollback);

        CollectionAssert.AreEqual(new[] { "l3", "l4", "l5" }, page.Lines.Select(l => l.Text).ToArray());
        CollectionAssert.AreEqual(new long[] { 3, 4, 5 }, page.Lines.Select(l => l.Sequence).ToArray());
        Assert.AreEqual(2, scrollback.EvictedLines);
        Assert.AreEqual(3, scrollback.LineCount);
        Assert.AreEqual(4, page.TruncatedBytes);
        Assert.AreEqual(6, scrollback.RetainedBytes);
    }

    [TestMethod]
    public void Append_BeyondByteCap_EvictsWholeOldestLinesByUtf8Size()
    {
        var scrollback = new TerminalScrollback(maxBytes: 10, maxLines: 100);

        scrollback.Append("aaaa\nbbbb\n");
        Assert.AreEqual(0, scrollback.EvictedLines);
        scrollback.Append("éé");
        var afterMultiByte = ReadAll(scrollback);
        scrollback.Append("é\n");
        var atCap = ReadAll(scrollback);
        scrollback.Append("z");
        var overCap = ReadAll(scrollback);

        // "éé" is 4 UTF-8 bytes: 4 + 4 + 4 exceeds 10, so the oldest line goes. 4 + 6 is exactly the cap and stays;
        // one more byte evicts the next oldest line.
        CollectionAssert.AreEqual(new[] { "bbbb", "éé" }, afterMultiByte.Lines.Select(l => l.Text).ToArray());
        CollectionAssert.AreEqual(new[] { "bbbb", "ééé" }, atCap.Lines.Select(l => l.Text).ToArray());
        CollectionAssert.AreEqual(new[] { "ééé", "z" }, overCap.Lines.Select(l => l.Text).ToArray());
        Assert.AreEqual(3, overCap.Lines[0].Sequence);
        Assert.AreEqual(8, overCap.TruncatedBytes);
        Assert.AreEqual(7, scrollback.RetainedBytes);
        Assert.AreEqual(2, scrollback.EvictedLines);
    }

    [TestMethod]
    public void Append_LineBeyondLineLimit_WrapsWithoutSplittingSurrogatePair()
    {
        var scrollback = new TerminalScrollback(maxBytes: 64 * 1024, maxLines: 100);
        var text = new string('a', scrollback.MaxLineBytes - 1) + "😀b";

        scrollback.Append(text + "\n");
        var lines = ReadAll(scrollback).Lines;

        Assert.HasCount(2, lines);
        Assert.AreEqual(TerminalLineEnd.Wrapped, lines[0].End);
        Assert.AreEqual(new string('a', scrollback.MaxLineBytes - 1), lines[0].Text);
        Assert.AreEqual(Line(2, "😀b", TerminalLineEnd.Newline), lines[1]);
        Assert.AreEqual(text, lines[0].Text + lines[1].Text);
    }

    [TestMethod]
    public void Append_OutputWithoutNewlines_StaysWithinByteCap()
    {
        var scrollback = new TerminalScrollback(maxBytes: 20_000, maxLines: 100);
        var chunk = new string('x', 1000);

        for (var i = 0; i < 500; i++)
        {
            scrollback.Append(chunk);
        }

        Assert.IsLessThan(20_001L, scrollback.RetainedBytes);
        Assert.IsGreaterThan(20_000L - scrollback.MaxLineBytes, scrollback.RetainedBytes);
        Assert.AreEqual(500_000 - scrollback.RetainedBytes, ReadAll(scrollback).TruncatedBytes);
    }

    [TestMethod]
    public void Append_FloodOfEmptyLines_StaysWithinLineCap()
    {
        var scrollback = new TerminalScrollback(maxBytes: 1024, maxLines: 100);

        scrollback.Append(new string('\n', 100_000));

        Assert.AreEqual(100, scrollback.LineCount);
        Assert.AreEqual(99_900, scrollback.EvictedLines);
        Assert.AreEqual(100_000, scrollback.Latest);
        Assert.AreEqual(99_901, ReadAll(scrollback).Lines[0].Sequence);
    }

    internal static TerminalOutputPage ReadAll(TerminalScrollback scrollback) => scrollback.Read(0, int.MaxValue, int.MaxValue).Value;

    private static TerminalLine Line(long sequence, string text, TerminalLineEnd end) => new(sequence, text, end);
}
