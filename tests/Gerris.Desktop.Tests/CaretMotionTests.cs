using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>G-069: moving and extending the one selection. Cases use <see cref="Marked"/> notation: <c>|</c> caret, <c>^</c> anchor.</summary>
[TestClass]
public sealed class CaretMotionTests
{
    private const string Grinning = "\uD83D\uDE00";
    private const int PageLines = 3;
    private const int TabWidth = 4;

    [TestMethod]
    [DataRow("|abc", "Right", "a|bc")]
    [DataRow("a|bc", "Left", "|abc")]
    [DataRow("|abc", "Left", "|abc")]
    [DataRow("abc|", "Right", "abc|")]
    [DataRow("a|" + Grinning + "b", "Right", "a" + Grinning + "|b", DisplayName = "Right over a surrogate pair")]
    [DataRow("a" + Grinning + "|b", "Left", "a|" + Grinning + "b", DisplayName = "Left over a surrogate pair")]
    [DataRow("a|\r\nb", "Right", "a\r\n|b", DisplayName = "Right over CR LF")]
    [DataRow("a\r\n|b", "Left", "a|\r\nb", DisplayName = "Left over CR LF")]
    [DataRow("e\u0301|x", "Left", "|e\u0301x", DisplayName = "Left over a base letter with its combining mark")]
    [DataRow("a^bc|d", "Left", "a|bcd", DisplayName = "Left collapses a selection to its start")]
    [DataRow("a^bc|d", "Right", "abc|d", DisplayName = "Right collapses a selection to its end")]
    [DataRow("a|bc^d", "Left", "a|bcd", DisplayName = "Left collapses a backward selection to its start")]
    [DataRow("a|bc^d", "Right", "abc|d", DisplayName = "Right collapses a backward selection to its end")]
    [DataRow("|foo  bar.baz", "WordRight", "foo|  bar.baz")]
    [DataRow("foo|  bar.baz", "WordRight", "foo  bar|.baz")]
    [DataRow("foo  bar|.baz", "WordRight", "foo  bar.|baz")]
    [DataRow("foo  bar.|baz", "WordRight", "foo  bar.baz|")]
    [DataRow("foo  bar.baz|", "WordLeft", "foo  bar.|baz")]
    [DataRow("foo  bar.|baz", "WordLeft", "foo  bar|.baz")]
    [DataRow("foo  bar|.baz", "WordLeft", "foo  |bar.baz")]
    [DataRow("foo  |bar.baz", "WordLeft", "|foo  bar.baz")]
    [DataRow("|snake_case9 x", "WordRight", "snake_case9| x", DisplayName = "underscore and digits belong to the word")]
    [DataRow("|na\u00EFve caf\u00E9", "WordRight", "na\u00EFve| caf\u00E9", DisplayName = "non-ASCII letters belong to the word")]
    [DataRow("ab|   ", "WordRight", "ab   |", DisplayName = "WordRight over trailing blanks stops at the line end")]
    [DataRow("ab|\r\ncd", "WordRight", "ab\r\n|cd", DisplayName = "WordRight at a line end steps over the terminator")]
    [DataRow("ab\r\n|cd", "WordLeft", "ab|\r\ncd", DisplayName = "WordLeft at a line start steps back over the terminator")]
    [DataRow("ab\r\ncd|ef\r\ngh", "LineStart", "ab\r\n|cdef\r\ngh")]
    [DataRow("ab\r\ncd|ef\r\ngh", "LineEnd", "ab\r\ncdef|\r\ngh")]
    [DataRow("a|b", "LineEnd", "ab|")]
    [DataRow("ab\n|", "LineStart", "ab\n|", DisplayName = "LineStart on an empty last line")]
    [DataRow("a|b\ncd", "DocumentEnd", "ab\ncd|")]
    [DataRow("ab\nc|d", "DocumentStart", "|ab\ncd")]
    [DataRow("abcdef\nab\nabc|def", "Up", "abcdef\nab|\nabcdef", DisplayName = "Up into a shorter line stops at its end")]
    [DataRow("abc|def\nab", "Down", "abcdef\nab|")]
    [DataRow("ab|c\nd", "Up", "|abc\nd", DisplayName = "Up on the first line goes to the start of the text")]
    [DataRow("a\nb|cd", "Down", "a\nbcd|", DisplayName = "Down on the last line goes to the end of the text")]
    [DataRow("\tx|\nabcdefgh", "Down", "\tx\nabcde|fgh", DisplayName = "a tab counts up to the next tab stop")]
    [DataRow("ab|\n\tx", "Down", "ab\n|\tx", DisplayName = "a column inside a tab stays in front of it")]
    [DataRow(Grinning + Grinning + "|\nabc", "Down", Grinning + Grinning + "\nab|c", DisplayName = "columns count characters, not code units")]
    [DataRow("a|\nb\nc\nd\ne", "PageDown", "a\nb\nc\nd|\ne")]
    [DataRow("a\nb\nc\nd|\ne", "PageUp", "a|\nb\nc\nd\ne")]
    [DataRow("a\nb|", "PageDown", "a\nb|", DisplayName = "PageDown past the last line goes to the end of the text")]
    public void Move_WithoutExtend_PlacesABareCaret(string before, string motion, string after)
    {
        Assert.AreEqual(after, Move(before, motion, extend: false));
    }

    [TestMethod]
    [DataRow("a|bc", "Right", "a^b|c")]
    [DataRow("a^b|c", "Right", "a^bc|")]
    [DataRow("a^b|c", "Left", "a|bc", DisplayName = "extending back onto the anchor leaves nothing selected")]
    [DataRow("ab|c", "Left", "a|b^c", DisplayName = "a backward selection keeps its anchor")]
    [DataRow("a|" + Grinning + "\r\nb", "Right", "a^" + Grinning + "|\r\nb")]
    [DataRow("a^" + Grinning + "|\r\nb", "Right", "a^" + Grinning + "\r\n|b")]
    [DataRow("x |foo bar", "WordRight", "x ^foo| bar")]
    [DataRow("ab\ncd|", "DocumentStart", "|ab\ncd^")]
    [DataRow("ab|cd", "LineEnd", "ab^cd|")]
    [DataRow("ab|c\ndef", "Down", "ab^c\nde|f")]
    [DataRow("a^b|c", "DocumentEnd", "a^bc|", DisplayName = "the anchor stays where the selection began")]
    public void Move_WithExtend_KeepsTheAnchorAndMovesTheCaret(string before, string motion, string after)
    {
        Assert.AreEqual(after, Move(before, motion, extend: true));
    }

    [TestMethod]
    public void Move_ConsecutiveVerticalMoves_RememberTheColumnUntilAnotherMove()
    {
        var text = Marked.Snapshot("abcdef\nab\nabcdef");
        var selection = TextSelection.At(5);
        int? column = null;

        selection = CaretMotions.Move(text, selection, CaretMotion.Down, false, PageLines, TabWidth, ref column);
        Assert.AreEqual(TextSelection.At(9), selection, "the short line cannot reach column 5");

        selection = CaretMotions.Move(text, selection, CaretMotion.Down, false, PageLines, TabWidth, ref column);
        Assert.AreEqual(TextSelection.At(15), selection, "column 5 is restored on the next long line");

        selection = CaretMotions.Move(text, selection, CaretMotion.Left, false, PageLines, TabWidth, ref column);
        selection = CaretMotions.Move(text, selection, CaretMotion.Up, false, PageLines, TabWidth, ref column);
        selection = CaretMotions.Move(text, selection, CaretMotion.Up, false, PageLines, TabWidth, ref column);
        Assert.AreEqual(TextSelection.At(4), selection, "a horizontal move sets a new column");
    }

    [TestMethod]
    public void Move_EveryMotionFromEveryValidPosition_LandsOnAValidPosition()
    {
        var text = "a\tb " + Grinning + "e\u0301\r\n\r\n  x_1.y\uD83C\uDDE9\uD83C\uDDEA\n\rz";
        foreach (var snapshot in new[] { Marked.Snapshot(text), Marked.FragmentedSnapshot(text) })
        {
            for (var offset = 0; offset <= snapshot.Length; offset++)
            {
                if (!TextBoundaries.IsBoundary(snapshot, offset))
                {
                    continue;
                }

                foreach (var motion in Enum.GetValues<CaretMotion>())
                {
                    int? column = null;
                    var moved = CaretMotions.Move(snapshot, TextSelection.At(offset), motion, extend: true, PageLines, TabWidth, ref column);

                    Assert.AreEqual(offset, moved.Anchor);
                    Assert.IsTrue(TextBoundaries.IsBoundary(snapshot, moved.Caret), $"{motion} from {offset} landed inside a character at {moved.Caret}");
                }
            }
        }
    }

    private static string Move(string before, string motion, bool extend)
    {
        var (text, selection) = Marked.Parse(before);
        int? column = null;
        var moved = CaretMotions.Move(Marked.Snapshot(text), selection, Enum.Parse<CaretMotion>(motion), extend, PageLines, TabWidth, ref column);
        return Marked.Format(text, moved);
    }
}
