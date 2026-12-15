using System.Globalization;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>G-070: what insert, Backspace and Delete do to the text. Cases use <see cref="Marked"/> notation: <c>|</c> caret, <c>^</c> anchor.</summary>
[TestClass]
public sealed class TextEditingTests
{
    private const string Grinning = "\uD83D\uDE00";
    private const string Family = "\uD83D\uDC68\u200D\uD83D\uDC69\u200D\uD83D\uDC67";
    private const string GermanFlag = "\uD83C\uDDE9\uD83C\uDDEA";
    private const string FrenchFlag = "\uD83C\uDDEB\uD83C\uDDF7";

    [TestMethod]
    [DataRow("ab|c", "a|c")]
    [DataRow("|abc", "|abc", DisplayName = "Backspace at the start changes nothing")]
    [DataRow("a^bc|d", "a|d", DisplayName = "Backspace removes the selection")]
    [DataRow("a|bc^d", "a|d", DisplayName = "Backspace removes a backward selection")]
    [DataRow("a" + Grinning + "|b", "a|b", DisplayName = "Backspace removes a whole surrogate pair")]
    [DataRow("a\r\n|b", "a|b", DisplayName = "Backspace at a line start joins the lines, removing CR LF together")]
    [DataRow("a\n|b", "a|b", DisplayName = "Backspace joins lines ending in LF")]
    [DataRow("a\r|b", "a|b", DisplayName = "Backspace joins lines ending in a lone CR")]
    [DataRow("a\r\n\r\n|", "a\r\n|", DisplayName = "Backspace removes one empty line")]
    [DataRow("xe\u0301|", "x|", DisplayName = "Backspace removes a letter together with its combining mark")]
    [DataRow("x" + Family + "|", "x|", DisplayName = "Backspace removes a ZWJ emoji sequence as one")]
    [DataRow(GermanFlag + FrenchFlag + "|", GermanFlag + "|", DisplayName = "Backspace removes one flag")]
    public void Backspace_Cases(string before, string after)
    {
        var (text, selection) = Marked.Parse(before);

        Assert.AreEqual(after, Apply(text, selection, TextEditing.Backspace(Marked.Snapshot(text), selection)));
    }

    [TestMethod]
    [DataRow("a|bc", "a|c")]
    [DataRow("abc|", "abc|", DisplayName = "Delete at the end changes nothing")]
    [DataRow("a^bc|d", "a|d", DisplayName = "Delete removes the selection")]
    [DataRow("a|bc^d", "a|d", DisplayName = "Delete removes a backward selection")]
    [DataRow("a|" + Grinning + "b", "a|b", DisplayName = "Delete removes a whole surrogate pair")]
    [DataRow("a|\r\nb", "a|b", DisplayName = "Delete at a line end joins the lines, removing CR LF together")]
    [DataRow("a|\nb", "a|b", DisplayName = "Delete joins lines ending in LF")]
    [DataRow("|\r\n\r\nb", "|\r\nb", DisplayName = "Delete removes one empty line")]
    [DataRow("|e\u0301x", "|x", DisplayName = "Delete removes a letter together with its combining mark")]
    [DataRow("x|" + GermanFlag + FrenchFlag, "x|" + FrenchFlag, DisplayName = "Delete removes one flag")]
    public void Delete_Cases(string before, string after)
    {
        var (text, selection) = Marked.Parse(before);

        Assert.AreEqual(after, Apply(text, selection, TextEditing.Delete(Marked.Snapshot(text), selection)));
    }

    [TestMethod]
    [DataRow("a|c", "b", "ab|c")]
    [DataRow("a^xyz|c", "b", "ab|c", DisplayName = "typing replaces the selection")]
    [DataRow("a|xyz^c", "b", "ab|c", DisplayName = "typing replaces a backward selection")]
    [DataRow("^a\r\nb|", "Z", "Z|", DisplayName = "typing replaces a selection across lines")]
    [DataRow("a|", Grinning, "a" + Grinning + "|", DisplayName = "the caret ends behind an inserted surrogate pair")]
    [DataRow("a^bc|", "", "a|", DisplayName = "inserting nothing over a selection removes it")]
    [DataRow("a|b", "", "a|b", DisplayName = "inserting nothing at a caret changes nothing")]
    [DataRow("a|b", "\r\n", "a\r\n|b")]
    public void Insert_Cases(string before, string typed, string after)
    {
        var (text, selection) = Marked.Parse(before);

        Assert.AreEqual(after, Apply(text, selection, TextEditing.Insert(selection, typed)));
    }

    [TestMethod]
    public void Backspace_AfterALoneSurrogate_RemovesJustThatCodeUnit()
    {
        // Lone surrogates cannot be written as attribute arguments.
        var text = "a" + '\uDE00' + "b";

        Assert.AreEqual(TextEdit.Delete(1, 1), TextEditing.Backspace(Marked.Snapshot(text), TextSelection.At(2)));
        Assert.AreEqual(TextEdit.Delete(1, 1), TextEditing.Delete(Marked.Snapshot(text), TextSelection.At(1)));
    }

    /// <summary>
    /// Reference: <see cref="StringInfo.ParseCombiningCharacters"/> segments the whole string into text elements.
    /// At every caret position Backspace must remove exactly the element in front of it and Delete the element behind
    /// it, although the editor only ever looks at a small window of a piece-tree snapshot.
    /// </summary>
    [TestMethod]
    public void BackspaceAndDelete_AtEveryCaretPosition_MatchWholeStringSegmentation()
    {
        var longLine = string.Concat(Enumerable.Repeat("\u65E5\u672C\u8A9E" + Grinning + "e\u0301", 80));
        string[] samples =
        [
            string.Empty,
            "plain ascii\twith tab",
            "a\r\nb\rc\nd\r\n\r\n",
            "x" + Grinning + "y" + Family + "z" + GermanFlag + FrenchFlag,
            "e\u0301\u0301a\u0300 \u0915\u094D\u0937",
            longLine + "\r\n" + longLine,
        ];

        foreach (var text in samples)
        {
            int[] stops = [.. StringInfo.ParseCombiningCharacters(text), text.Length];
            foreach (var snapshot in new[] { Marked.Snapshot(text), Marked.FragmentedSnapshot(text) })
            {
                for (var i = 0; i < stops.Length; i++)
                {
                    var caret = TextSelection.At(stops[i]);
                    var removedInFront = i == 0 ? null : TextEdit.Delete(stops[i - 1], stops[i] - stops[i - 1]);
                    var removedBehind = i == stops.Length - 1 ? null : TextEdit.Delete(stops[i], stops[i + 1] - stops[i]);

                    Assert.AreEqual(removedInFront, TextEditing.Backspace(snapshot, caret), $"Backspace at {stops[i]} of a {text.Length}-unit text");
                    Assert.AreEqual(removedBehind, TextEditing.Delete(snapshot, caret), $"Delete at {stops[i]} of a {text.Length}-unit text");
                }
            }
        }
    }

    /// <summary>The marked text after <paramref name="edit"/>, or the unchanged input when the keystroke does nothing.</summary>
    private static string Apply(string text, TextSelection selection, TextEdit? edit) =>
        edit is null
            ? Marked.Format(text, selection)
            : Marked.Format(
                text.Remove(edit.Range.Start, edit.Range.Length).Insert(edit.Range.Start, edit.NewText),
                TextSelection.At(TextEditing.CaretAfter(edit)));
}
