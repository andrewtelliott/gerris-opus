using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;
using Gerris.Languages.Definitions;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-073: Tab indents and Shift+Tab outdents with the language's unit and width. Cases use <see cref="Marked"/>
/// notation (<c>|</c> caret, <c>^</c> anchor); a case whose text and selection come back unchanged made no edit.
/// </summary>
[TestClass]
public sealed class IndentCommandsTests
{
    private static readonly IndentationSettings FourSpaces = IndentationSettings.Default;

    private static PlatformHotkeyConfiguration Keys => Application.Current!.PlatformSettings!.HotkeyConfiguration;

    [TestMethod]
    [DataRow("a^a\nbb\nc|c", "    a^a\n    bb\n    c|c", DisplayName = "every touched line; both ends stay on their text")]
    [DataRow("a|a\nb^b", "    a|a\n    b^b", DisplayName = "a backward selection stays backward")]
    [DataRow("^aa\nbb\n|cc", "^    aa\n    bb\n|cc", DisplayName = "an end at column 0 does not touch its line; a start at column 0 stays there")]
    [DataRow("^ab\n|cd", "^    ab\n|cd", DisplayName = "one whole line selected with its terminator")]
    [DataRow("^a\n\n  \n\t\nb|", "^    a\n\n  \n\t\n    b|", DisplayName = "empty and whitespace-only lines are left alone")]
    [DataRow("^\n \t\n|", "^\n \t\n|", DisplayName = "only blank lines: nothing to do")]
    [DataRow("^\tx\n  y|", "^    \tx\n      y|", DisplayName = "the unit goes in front of whatever whitespace a line has")]
    [DataRow("a^a\r\n\r\nb|b\r\n", "    a^a\r\n\r\n    b|b\r\n", DisplayName = "CR LF document")]
    [DataRow("a^a\rb|b\r", "    a^a\r    b|b\r", DisplayName = "CR document")]
    [DataRow("^a\nb\n|", "^    a\n    b\n|", DisplayName = "selection to the end of a text that ends with a terminator")]
    public void Indent_OfASelectionSpanningLines_IndentsEveryTouchedLineThatHasText(string before, string after) =>
        Assert.AreEqual(after, Run(before, outdent: false, FourSpaces));

    [TestMethod]
    [DataRow("ab|c", "ab    |c", DisplayName = "at the caret, not at the line start")]
    [DataRow("a^bc|d", "a    |d", DisplayName = "a selection inside one line is replaced")]
    [DataRow("a|bc^d", "a    |d", DisplayName = "a backward selection inside one line is replaced")]
    [DataRow("|", "    |", DisplayName = "empty document")]
    [DataRow("x\n|\ny", "x\n    |\ny", DisplayName = "caret on an empty line")]
    [DataRow("x\r\n|y", "x\r\n    |y", DisplayName = "caret behind CR LF")]
    [DataRow("x\r|", "x\r    |", DisplayName = "caret on the empty last line behind a lone CR")]
    public void Indent_WithoutASelectionSpanningLines_InsertsOneUnitAtTheCaret(string before, string after) =>
        Assert.AreEqual(after, Run(before, outdent: false, FourSpaces));

    [TestMethod]
    [DataRow(true, 4, "a^a\nb|b", "\ta^a\n\tb|b", DisplayName = "tabs: one tab per line")]
    [DataRow(true, 4, "ab|", "ab\t|", DisplayName = "tabs: one tab at the caret")]
    [DataRow(false, 2, "a^a\nb|b", "  a^a\n  b|b", DisplayName = "two spaces per line")]
    [DataRow(false, 8, "ab|", "ab        |", DisplayName = "eight spaces at the caret")]
    public void Indent_UsesTheConfiguredUnit(bool useTabs, int size, string before, string after) =>
        Assert.AreEqual(after, Run(before, outdent: false, new IndentationSettings(useTabs, size)));

    [TestMethod]
    [DataRow("    a|b", "a|b", DisplayName = "one level of spaces")]
    [DataRow("\ta|b", "a|b", DisplayName = "one tab")]
    [DataRow("  a|b", "a|b", DisplayName = "fewer spaces than a level: all of them")]
    [DataRow("      a|b", "  a|b", DisplayName = "more spaces than a level: one level")]
    [DataRow("\t\ta|", "\ta|", DisplayName = "two tabs: one")]
    [DataRow("  \ta|b", "a|b", DisplayName = "spaces and the tab that completes the level")]
    [DataRow("    \ta|b", "\ta|b", DisplayName = "a full level of spaces in front of a tab: the spaces only")]
    [DataRow("\t  a|", "  a|", DisplayName = "a tab in front of spaces: the tab only")]
    [DataRow("a|b", "a|b", DisplayName = "no leading whitespace: nothing to do")]
    [DataRow("a\n|\n", "a\n|\n", DisplayName = "caret on an empty line: nothing to do")]
    [DataRow("a  |  b", "a  |  b", DisplayName = "whitespace inside the line is not indentation")]
    public void Outdent_AtACaret_RemovesUpToOneLevelFromTheFrontOfItsLine(string before, string after) =>
        Assert.AreEqual(after, Run(before, outdent: true, FourSpaces));

    [TestMethod]
    [DataRow("    a^a\n  bb\n\n\tc|c\ndd", "a^a\nbb\n\nc|c\ndd", DisplayName = "every touched line by what it has; both ends stay on their text")]
    [DataRow("    a|a\n    b^b", "a|a\nb^b", DisplayName = "a backward selection stays backward")]
    [DataRow("^    a\n|    b", "^a\n|    b", DisplayName = "an end at column 0 does not touch its line")]
    [DataRow("  ^  a\n  |  b", "^a\n|b", DisplayName = "ends inside removed whitespace move to their line starts")]
    [DataRow("  |    ab", "|  ab", DisplayName = "a caret inside the removed level")]
    [DataRow("      |ab", "  |ab", DisplayName = "a caret behind the removed level")]
    [DataRow("|    ab", "|ab", DisplayName = "a caret at column 0")]
    [DataRow("^    \n  x|", "^\nx|", DisplayName = "whitespace-only lines lose a level too")]
    [DataRow("    a^a\r\n\tb|b\r\n", "a^a\r\nb|b\r\n", DisplayName = "CR LF document")]
    [DataRow("    a^a\r    b|b", "a^a\rb|b", DisplayName = "CR document, last line without terminator")]
    [DataRow("^a\nb|", "^a\nb|", DisplayName = "no touched line is indented: nothing to do")]
    [DataRow("a\r^  \nb|", "a\r^  \nb|", DisplayName = "a blank line between a lone CR and an LF is kept, or the two would become one CR LF")]
    public void Outdent_OfASelection_MapsBothEndsThroughTheRemovedWhitespace(string before, string after) =>
        Assert.AreEqual(after, Run(before, outdent: true, FourSpaces));

    [TestMethod]
    [DataRow(2, "    a|", "  a|", DisplayName = "size 2: two of four spaces")]
    [DataRow(2, "\ta|", "a|", DisplayName = "size 2: a tab is one level")]
    [DataRow(2, " \tx|", "x|", DisplayName = "size 2: a space and the tab behind it")]
    [DataRow(8, "    \tx|", "x|", DisplayName = "size 8: four spaces and a tab end at column 8")]
    [DataRow(8, "      x|", "x|", DisplayName = "size 8: six spaces are less than a level")]
    [DataRow(8, "          x|", "  x|", DisplayName = "size 8: eight of ten spaces")]
    public void Outdent_MeasuresALevelInColumnsOfTheConfiguredSize(int size, string before, string after)
    {
        Assert.AreEqual(after, Run(before, outdent: true, new IndentationSettings(UseTabs: false, size)));
        Assert.AreEqual(after, Run(before, outdent: true, new IndentationSettings(UseTabs: true, size)), "outdent removes what is there, whatever the unit");
    }

    [TestMethod]
    [TestCategory("UI")]
    public void TabKey_OnSelectedLines_IndentsWithTheSessionsLanguage_AsOneUndoStep()
    {
        UiSession.Run(() =>
        {
            const string Text = "one\r\n\r\ntwo\r\nthree";
            var editor = new EditorHarness(Text, NewlineKind.CrLf);
            editor.Session.Language = new LanguageDefinition("tabbed", Indentation: new IndentationSettings(UseTabs: true));
            editor.Session.Select(new TextSelection(Anchor: 9, Caret: 1)); // backwards from "tw|o" to "o|ne"
            var version = editor.Document.Version.Value;

            editor.Press(Key.Tab);

            AssertText(editor, "\tone\r\n\r\n\ttwo\r\nthree");
            Assert.AreEqual(new TextSelection(Anchor: 11, Caret: 2), editor.Session.Selection, "the same text is selected, in the same direction");
            Assert.AreEqual(2, editor.Editor.TextArea.Caret.Offset, "caret shown by the view");
            Assert.AreEqual(2, editor.Editor.TextArea.Selection.SurroundingSegment.Offset, "selection shown by the view");
            Assert.AreEqual(11, editor.Editor.TextArea.Selection.SurroundingSegment.EndOffset, "selection shown by the view");
            Assert.AreEqual(version + 1, editor.Document.Version.Value, "all lines are one core version");
            Assert.AreEqual(1, editor.Document.UndoDepth);

            editor.Press(Keys.Undo[0]);
            AssertText(editor, Text);
            Assert.AreEqual(0, editor.Document.UndoDepth, "one undo removes the indentation of every line");
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void ShiftTabKey_OutdentsTheTouchedLines_AsOneUndoStep()
    {
        UiSession.Run(() =>
        {
            const string Text = "        a\n  b\n\tc\nd";
            var editor = new EditorHarness(Text);
            editor.Session.SelectAll();
            var version = editor.Document.Version.Value;

            editor.Press(Key.Tab, RawInputModifiers.Shift);

            AssertText(editor, "    a\nb\nc\nd");
            Assert.AreEqual(new TextSelection(Anchor: 0, Caret: 11), editor.Session.Selection, "everything is still selected");
            Assert.AreEqual(version + 1, editor.Document.Version.Value, "all lines are one core version");
            Assert.AreEqual(1, editor.Document.UndoDepth);

            editor.Press(Keys.Undo[0]);
            AssertText(editor, Text);
            Assert.AreEqual(0, editor.Document.UndoDepth, "one undo restores every line");

            // Nothing left to remove: the key is still the editor's (no new version, the text area keeps the focus).
            editor.Session.Select(TextSelection.At(Text.Length));
            editor.Press(Key.Tab, RawInputModifiers.Shift);
            AssertText(editor, Text);
            Assert.AreEqual(version + 2, editor.Document.Version.Value, "only the outdent and its undo made versions");
            Assert.IsTrue(editor.Editor.TextArea.IsFocused);
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void TabThenShiftTab_OnASelection_ReturnToTheSameTextAndSelection()
    {
        UiSession.Run(() =>
        {
            const string Text = "if x:\n  y\nz";
            var editor = new EditorHarness(Text);
            var selection = new TextSelection(Anchor: 3, Caret: 8); // "x:\n  " — from inside line 0 to behind line 1's indentation
            editor.Session.Select(selection);

            editor.Press(Key.Tab);
            AssertText(editor, "    if x:\n      y\nz");
            Assert.AreEqual(new TextSelection(Anchor: 7, Caret: 16), editor.Session.Selection);

            editor.Press(Key.Tab, RawInputModifiers.Shift);
            AssertText(editor, Text);
            Assert.AreEqual(selection, editor.Session.Selection);
            Assert.AreEqual(2, editor.Document.UndoDepth, "one step per key");
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void TabKey_WithoutAMultiLineSelection_InsertsTheUnitOfTheCurrentLanguage()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("ab");
            editor.Session.Select(TextSelection.At(1));

            editor.Press(Key.Tab);
            AssertText(editor, "a    b");
            Assert.AreEqual(TextSelection.At(5), editor.Session.Selection, "no language: four spaces, caret behind them");

            editor.Session.Language = new LanguageDefinition("tabbed", Indentation: new IndentationSettings(UseTabs: true));
            editor.Session.Select(new TextSelection(Anchor: 1, Caret: 5));
            editor.Press(Key.Tab);
            AssertText(editor, "a\tb");
            Assert.AreEqual(TextSelection.At(2), editor.Session.Selection, "the selected spaces were replaced by the language's tab");
            Assert.AreEqual(2, editor.Editor.TextArea.Caret.Offset, "caret shown by the view");
            Assert.AreEqual(2, editor.Document.UndoDepth);
            editor.Close();
        });
    }

    private static void AssertText(EditorHarness editor, string text)
    {
        Assert.AreEqual(text, editor.CoreText, "core text");
        Assert.AreEqual(text, editor.ViewText, "view text");
    }

    /// <summary>
    /// Runs the command on <paramref name="marked"/> and commits its edits to a core document as one batch (which
    /// rejects unsorted or overlapping edits); the result is the new text with the command's selection marked.
    /// The same command computed on a snapshot stored one code unit per piece must be identical.
    /// </summary>
    private static string Run(string marked, bool outdent, IndentationSettings indentation)
    {
        var (text, selection) = Marked.Parse(marked);
        var document = new Document(TextBuffer.FromText(text), new DocumentFormat(TextEncodingKind.Utf8, NewlineKind.Lf));
        var change = Compute(document.Snapshot, selection, outdent, indentation);
        var fragmented = Compute(Marked.FragmentedSnapshot(text), selection, outdent, indentation);
        if (change is null)
        {
            Assert.IsNull(fragmented, "piece borders must not matter");
            return Marked.Format(text, selection);
        }

        Assert.IsNotNull(fragmented, "piece borders must not matter");
        Assert.AreEqual(change.Selection, fragmented.Selection, "piece borders must not matter");
        Assert.IsTrue(change.Edits.SequenceEqual(fragmented.Edits), "piece borders must not matter");

        var committed = document.ApplyEdits(document.Version, change.Edits);
        Assert.IsTrue(committed.IsSuccess, "the core accepts the edits as one batch");
        Assert.AreEqual(1, document.UndoDepth);
        return Marked.Format(document.Snapshot.GetText(), change.Selection);
    }

    private static IndentChange? Compute(TextSnapshot text, TextSelection selection, bool outdent, IndentationSettings indentation) =>
        outdent ? IndentCommands.Outdent(text, selection, indentation) : IndentCommands.Indent(text, selection, indentation);
}
