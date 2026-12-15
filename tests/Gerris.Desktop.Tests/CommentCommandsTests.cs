using System.Text;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;
using Gerris.Languages.Definitions;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-075: comment toggle for the lines a selection touches. Cases use <see cref="Marked"/> notation: <c>|</c> caret,
/// <c>^</c> anchor. Every case runs on the text stored as one piece and stored one code unit per piece.
/// </summary>
[TestClass]
public sealed class CommentCommandsTests
{
    private const string NoEdit = "<no edit>";

    private static PlatformHotkeyConfiguration Keys => Application.Current!.PlatformSettings!.HotkeyConfiguration;

    [TestMethod]
    [DataRow("//", "on|e", "// on|e", DisplayName = "caret only: its line is commented and the caret stays in the same text")]
    [DataRow("//", "|one", "// |one", DisplayName = "a caret where the marker goes stays in front of the text")]
    [DataRow("//", "| x", "| // x", DisplayName = "a caret in the indentation stays there")]
    [DataRow("//", "^one\ntwo|\nthree", "// ^one\n// two|\nthree", DisplayName = "selected lines; the marker added at the selection start stays outside the selection")]
    [DataRow("//", "|one\ntwo^", "// |one\n// two^", DisplayName = "backward selection keeps its direction")]
    [DataRow("//", "^one\n|two", "// ^one\n|two", DisplayName = "a selection ending at column 0 does not touch that line")]
    [DataRow("//", "^a\n|", "// ^a\n|", DisplayName = "the empty last line behind a selected line is not touched")]
    [DataRow("//", "  ^a\n  |b", "  // ^a\n  |// b", DisplayName = "a marker added exactly at the selection end stays outside the selection")]
    [DataRow("#", "    ^if x:\n        y|", "    # ^if x:\n    #     y|", DisplayName = "markers line up at the least indented line")]
    [DataRow("--", "  sel|ect 1", "  -- sel|ect 1", DisplayName = "two-character marker")]
    [DataRow("//", "^a\r\nb|\r\nc", "// ^a\r\n// b|\r\nc", DisplayName = "CR LF lines")]
    [DataRow("//", "^a\rb|", "// ^a\r// b|", DisplayName = "CR lines")]
    public void LineMarker_UncommentedLines_GetTheMarkerAndASpace(string marker, string before, string after) =>
        AssertToggle(after, before, new CommentSettings(marker));

    [TestMethod]
    [DataRow("//", "// ^one\n//two|", "^one\ntwo|", DisplayName = "the marker goes with one space behind it, or alone when there is none")]
    [DataRow("//", "  /|/ x", "  |x", DisplayName = "a caret inside the marker lands where the marker was")]
    [DataRow("#", "^    # a\n  # b|", "^    a\n  b|", DisplayName = "each line loses the marker behind its own indentation")]
    [DataRow("//", "|//  a", "| a", DisplayName = "only one space goes with the marker")]
    [DataRow("//", "|//\ta", "|\ta", DisplayName = "a tab behind the marker stays")]
    [DataRow("//", "//|", "|", DisplayName = "a line that is only the marker")]
    [DataRow("//", "|// // a", "|// a", DisplayName = "one marker per toggle")]
    [DataRow("--", "^-- a\n--b|", "^a\nb|", DisplayName = "two-character marker")]
    [DataRow("#", "^# a\r\n# b|\r\n", "^a\r\nb|\r\n", DisplayName = "CR LF lines")]
    [DataRow("#", "^#\r\n# b|", "^\r\nb|", DisplayName = "the terminator behind a bare marker stays whole")]
    public void LineMarker_AllLinesCommented_LoseTheMarkerAndOneSpace(string marker, string before, string after) =>
        AssertToggle(after, before, new CommentSettings(marker));

    [TestMethod]
    [DataRow("//", "^// a\nb|", "// ^// a\n// b|", DisplayName = "commented then uncommented")]
    [DataRow("//", "^a\n    // b|", "// ^a\n//     // b|", DisplayName = "uncommented then commented deeper")]
    [DataRow("#", "^# a\nb\n# c|", "# ^# a\n# b\n# # c|", DisplayName = "one uncommented line between commented ones")]
    [DataRow("//", "|x // y", "// |x // y", DisplayName = "a marker behind code does not make the line a comment")]
    public void LineMarker_MixedSelection_CommentsEveryLine(string marker, string before, string after) =>
        AssertToggle(after, before, new CommentSettings(marker));

    [TestMethod]
    [DataRow("^a\n\n  \nb|", "// ^a\n\n  \n// b|", DisplayName = "empty and whitespace-only lines get no marker")]
    [DataRow("^    a\n\n    b|", "^    // a\n\n    // b|", DisplayName = "a blank line does not pull the marker column to 0")]
    [DataRow("^// a\n\n// b|", "^a\n\nb|", DisplayName = "a blank line between commented lines does not make the selection mixed")]
    [DataRow("^\n  \t|\n", NoEdit, DisplayName = "only blank lines: nothing to toggle")]
    [DataRow("a\n|\nb", NoEdit, DisplayName = "a caret on an empty line: nothing to toggle")]
    public void LineMarker_BlankLines_AreLeftAlone(string before, string after) =>
        AssertToggle(after, before, new CommentSettings("//"));

    [TestMethod]
    [DataRow(4, "^\tfoo\n    bar|", "^\t// foo\n    // bar|", DisplayName = "a tab and four spaces are the same column")]
    [DataRow(4, "^\t\ta\n    b|", "^\t// \ta\n    // b|", DisplayName = "the marker goes between the tabs at the common column")]
    [DataRow(2, "^\t\ta\n    b|", "^\t\t// a\n    // b|", DisplayName = "the same text with tab stops every 2 columns")]
    [DataRow(4, "^  a\n\tb|", "^  // a\n// \tb|", DisplayName = "a tab that jumps over the column keeps the marker in front of it")]
    [DataRow(4, "^\t// a\n\t\t//b|", "^\ta\n\t\tb|", DisplayName = "tab-indented comments are removed")]
    public void LineMarker_TabIndentation_UsesVisualColumns(int tabSize, string before, string after) =>
        AssertToggle(after, before, new CommentSettings("//"), tabSize);

    [TestMethod]
    [DataRow("/*", "*/", "a|b", "/* a|b */", DisplayName = "caret only: the line's text is wrapped")]
    [DataRow("/*", "*/", "|ab", "/* |ab */", DisplayName = "a caret in front of the text stays in front of it")]
    [DataRow("/*", "*/", "ab|", "/* ab| */", DisplayName = "a caret behind the text stays behind it")]
    [DataRow("/*", "*/", "^ab|", "/* ^ab| */", DisplayName = "both markers stay outside a selection that covers exactly the text")]
    [DataRow("<!--", "-->", "  ^<p>\n  </p>|  \n", "  <!-- ^<p>\n  </p>| -->  \n", DisplayName = "one block around the touched lines, inside their surrounding whitespace")]
    [DataRow("/*", "*/", "^\n  a\n\n|", "^\n  /* a */\n\n|", DisplayName = "blank lines around the text stay outside the block")]
    [DataRow("/*", "*/", "^a\r\nb|\r\n", "/* ^a\r\nb| */\r\n", DisplayName = "CR LF lines")]
    [DataRow("<!--", "-->", "  <!-- ^<p>\n  </p>| -->", "  ^<p>\n  </p>|", DisplayName = "a wrapped block is unwrapped, one space inside each marker included")]
    [DataRow("/*", "*/", "|/*a*/", "|a", DisplayName = "markers without spaces inside")]
    [DataRow("/*", "*/", "/* */|", "|", DisplayName = "an empty block with one space")]
    [DataRow("/*", "*/", "/**/|", "|", DisplayName = "an empty block")]
    [DataRow("/*", "*/", "|/* a */ b", "/* |/* a */ b */", DisplayName = "text that only starts with a comment is wrapped")]
    [DataRow("/*", "*/", "|/*/", "/* |/*/ */", DisplayName = "one character cannot be part of both markers")]
    [DataRow("/*", "*/", "  |\n", NoEdit, DisplayName = "only blank lines: nothing to toggle")]
    public void BlockOnlyLanguage_WrapsOrUnwrapsTheTextOfTheTouchedLines(string start, string end, string before, string after) =>
        AssertToggle(after, before, new CommentSettings(Block: new BlockComment(start, end)));

    [TestMethod]
    [DataRow("a|", "// a|")]
    [DataRow("/* a */|", "// /* a */|", DisplayName = "a block comment is ordinary text to the line marker")]
    public void LanguageWithBothForms_UsesTheLineMarker(string before, string after) =>
        AssertToggle(after, before, new CommentSettings("//", new BlockComment("/*", "*/")));

    [TestMethod]
    [DataRow("a|b")]
    [DataRow("^// a\n/* b */|")]
    public void LanguageWithoutMarkers_MakesNoEdit(string before) => AssertToggle(NoEdit, before, CommentSettings.None);

    [TestMethod]
    [TestCategory("UI")]
    public void CommandSlash_TogglesTheSelectedLines_OneUndoStepEachAndTheSelectionKeepsItsText()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("    one\r\n\r\n    two\r\nthree", NewlineKind.CrLf);
            editor.Session.Language = Language(new CommentSettings("//"));
            editor.Session.Select(new TextSelection(Anchor: 4, Caret: 18));
            var version = editor.Document.Version.Value;

            PressToggle(editor);
            AssertState(editor, "    // ^one\r\n\r\n    // two|\r\nthree", undoDepth: 1);
            Assert.AreEqual(version + 1, editor.Document.Version.Value, "two markers, one core version");

            PressToggle(editor);
            AssertState(editor, "    ^one\r\n\r\n    two|\r\nthree", undoDepth: 2);

            editor.Press(Keys.Undo[0]);
            Assert.AreEqual(Show("    // one\r\n\r\n    // two\r\nthree"), Show(editor.CoreText), "one undo restores both markers");
            editor.Press(Keys.Undo[0]);
            Assert.AreEqual(Show("    one\r\n\r\n    two\r\nthree"), Show(editor.CoreText), "one undo removes both markers");
            Assert.AreEqual(0, editor.Document.UndoDepth);
            Assert.AreEqual(editor.CoreText, editor.ViewText);
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void ToggleLineComment_BlockOnlyLanguage_KeepsBothMarkersOutsideTheSelection()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("  a {}\n  b {}\n");
            editor.Session.Language = Language(new CommentSettings(Block: new BlockComment("/*", "*/")));
            editor.Session.Select(new TextSelection(Anchor: 2, Caret: 13));

            Assert.IsTrue(editor.Session.ToggleLineComment());
            AssertState(editor, "  /* ^a {}\n  b {}| */\n", undoDepth: 1);

            Assert.IsTrue(editor.Session.ToggleLineComment());
            AssertState(editor, "  ^a {}\n  b {}|\n", undoDepth: 2);
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void CommandSlash_WithoutALanguageOrWithoutMarkers_CommitsNothing()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("a\nb");
            editor.Session.Select(new TextSelection(Anchor: 0, Caret: 3));
            var version = editor.Document.Version;

            editor.Session.Language = null;
            PressToggle(editor);
            Assert.IsFalse(editor.Session.ToggleLineComment());

            editor.Session.Language = Language(CommentSettings.None);
            PressToggle(editor);
            Assert.IsFalse(editor.Session.ToggleLineComment());

            AssertState(editor, "^a\nb|", undoDepth: 0);
            Assert.AreEqual(version, editor.Document.Version);
            Assert.IsFalse(editor.Document.IsDirty);
            editor.Close();
        });
    }

    private static LanguageDefinition Language(CommentSettings comments) => new("test", Comments: comments);

    /// <summary>The slash key with the platform's command modifier (key and raw modifiers share their bit values).</summary>
    private static void PressToggle(EditorHarness editor) =>
        editor.Press(Key.OemQuestion, (RawInputModifiers)(int)Keys.CommandModifiers);

    private static void AssertState(EditorHarness editor, string marked, int undoDepth)
    {
        Assert.AreEqual(Show(marked), Show(Marked.Format(editor.CoreText, editor.Session.Selection)));
        Assert.AreEqual(Show(editor.CoreText), Show(editor.ViewText));
        Assert.AreEqual(editor.Session.Selection.Caret, editor.Editor.TextArea.Caret.Offset, "the view shows the session's caret");
        Assert.AreEqual(undoDepth, editor.Document.UndoDepth);
        Assert.AreEqual(editor.Document.Version, editor.Session.Mirror.Version);
    }

    private static void AssertToggle(string expected, string before, CommentSettings comments, int tabSize = 4)
    {
        var (text, selection) = Marked.Parse(before);

        Assert.AreEqual(Show(expected), Show(Apply(text, CommentCommands.Toggle(Marked.Snapshot(text), selection, comments, tabSize))));
        Assert.AreEqual(
            Show(expected),
            Show(Apply(text, CommentCommands.Toggle(Marked.FragmentedSnapshot(text), selection, comments, tabSize))),
            "the same toggle when markers and terminators straddle piece borders");
    }

    /// <summary>The marked text after <paramref name="toggle"/>, or <see cref="NoEdit"/> when there is none.</summary>
    private static string Apply(string text, CommentToggle? toggle)
    {
        if (toggle is not { } made)
        {
            return NoEdit;
        }

        // Last edit first, so the offsets of earlier edits stay valid.
        var changed = new StringBuilder(text);
        for (var i = made.Edits.Count - 1; i >= 0; i--)
        {
            var edit = made.Edits[i];
            changed.Remove(edit.Range.Start, edit.Range.Length).Insert(edit.Range.Start, edit.NewText);
        }

        return Marked.Format(changed.ToString(), made.Selection);
    }

    /// <summary>Terminators and tabs spelled out, so a failure message tells them apart.</summary>
    private static string Show(string text) =>
        text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);
}
