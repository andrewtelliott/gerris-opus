using Avalonia.Input;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;
using Gerris.Languages.Definitions;

namespace Gerris.Desktop.Tests;

/// <summary>G-074: Enter continues the line's indentation, indents after a block opener and splits an opener/closer pair.</summary>
[TestClass]
public sealed class AutoIndentTests
{
    private static readonly IndentationSettings Braces = new(IncreaseAfter: ["{", "("], DecreaseBefore: ["}", ")"]);
    private static readonly IndentationSettings TabbedBraces = new(UseTabs: true, IncreaseAfter: ["{"], DecreaseBefore: ["}"]);
    private static readonly IndentationSettings Colon = new(IncreaseAfter: [":"]);

    [TestMethod]
    [DataRow("    foo();|", "    foo();\n    |", DisplayName = "end of an indented line")]
    [DataRow("    foo|bar", "    foo\n    |bar", DisplayName = "middle of a line")]
    [DataRow("\t  a,|  \tb", "\t  a,\n\t  |b", DisplayName = "mixed indentation is repeated as is; blanks behind the caret are dropped")]
    [DataRow("|", "\n|", DisplayName = "empty document")]
    [DataRow("|abc", "\n|abc", DisplayName = "document start")]
    [DataRow("a\n  b|", "a\n  b\n  |", DisplayName = "document end")]
    [DataRow("    |", "    \n    |", DisplayName = "blank line")]
    [DataRow("  |  x", "  \n    |x", DisplayName = "inside the leading whitespace the text keeps its column")]
    [DataRow("|    x", "\n    |x", DisplayName = "in front of the leading whitespace")]
    [DataRow("    foo();|}", "    foo();\n    |}", DisplayName = "a closer without its opener is an ordinary line")]
    [DataRow("    }|", "    }\n    |", DisplayName = "behind a closer")]
    public void OrdinaryLine_RepeatsTheLeadingWhitespace(string before, string after) =>
        Assert.AreEqual(after, Enter(before, Braces));

    [TestMethod]
    [DataRow("if (x) {|", "if (x) {\n    |", DisplayName = "opener at the line end")]
    [DataRow("    if (x) {  |", "    if (x) {  \n        |", DisplayName = "blanks between opener and caret")]
    [DataRow("    call(|a, b);", "    call(\n        |a, b);", DisplayName = "opener in the middle of a line")]
    [DataRow("    x = {|  1 };", "    x = {\n        |1 };", DisplayName = "text behind the opener that is no closer")]
    public void BlockOpenerInFrontOfTheCaret_AddsOneUnit(string before, string after) =>
        Assert.AreEqual(after, Enter(before, Braces));

    [TestMethod]
    [DataRow("    if (x) {|}", "    if (x) {\n        |\n    }", DisplayName = "between the braces")]
    [DataRow("{ | }", "{ \n    |\n}", DisplayName = "blanks around the caret")]
    [DataRow("  f(|);", "  f(\n      |\n  );", DisplayName = "the closer takes the rest of the line with it")]
    [DataRow("a\n  {|}\nb", "a\n  {\n      |\n  }\nb", DisplayName = "inside a document")]
    public void CaretBetweenOpenerAndCloser_PutsTheCloserOnItsOwnLineAtTheOriginalIndentation(string before, string after) =>
        Assert.AreEqual(after, Enter(before, Braces));

    [TestMethod]
    public void TabIndentedLanguage_AddsATabNotSpaces()
    {
        Assert.AreEqual("\tif x {\n\t\t|", Enter("\tif x {|", TabbedBraces));
        Assert.AreEqual("\tif x {\n\t\t|\n\t}", Enter("\tif x {|}", TabbedBraces));

        // The unit is the language's even when the line itself is indented differently.
        Assert.AreEqual("  if x {\n  \t|", Enter("  if x {|", TabbedBraces));
    }

    [TestMethod]
    public void PythonColon_OpensABlockOnlyAtTheEndOfTheTextInFrontOfTheCaret()
    {
        Assert.AreEqual("def f():\n    |", Enter("def f():|", Colon));
        Assert.AreEqual("    if x:  \n        |", Enter("    if x:  |", Colon));
        Assert.AreEqual("    d = {1: 2}\n    |", Enter("    d = {1: 2}|", Colon));
    }

    [TestMethod]
    [DataRow("    if (x) {|}")]
    [DataRow("    if (x) {|")]
    public void LanguageWithoutRulesOrNoLanguage_UsesOnlyTheLeadingWhitespace(string before)
    {
        var after = before.Replace("|", "\n    |", StringComparison.Ordinal);

        Assert.AreEqual(after, Enter(before, IndentationSettings.Default));
        Assert.AreEqual(after, Enter(before, rules: null));
    }

    [TestMethod]
    public void CrLfDocument_EveryInsertedBreakIsCrLfAndLinesAreFoundByIt()
    {
        Assert.AreEqual("a\r\n  b {\r\n      |\r\n  }\r\nc", Enter("a\r\n  b {|}\r\nc", Braces, "\r\n"));
        Assert.AreEqual("a\r\n  b\r\n  |\r\nc", Enter("a\r\n  b|\r\nc", Braces, "\r\n"));

        // Blanks behind the caret are dropped up to the terminator, never the terminator itself.
        Assert.AreEqual("  a {\r\n      |\r\nc", Enter("  a {|  \r\nc", Braces, "\r\n"));
    }

    [TestMethod]
    public void Selection_IsReplacedAndTheRulesLookAtTheTextAroundIt()
    {
        Assert.AreEqual("    if (x) {\n        |\n    }", Enter("    if (x) {^ old(); |}", Braces));
        Assert.AreEqual("    if (x) {\n        |\n    }", Enter("    if (x) {| old(); ^}", Braces), "selected backwards");

        // Across lines: the indentation is that of the line the selection starts on.
        Assert.AreEqual("  one\n  |four", Enter("  one^ two\n        three |four", Braces));
        Assert.AreEqual("  f(\n      |\n  )", Enter("  f(^a,\n    b|)", Braces));
    }

    [TestMethod]
    [TestCategory("UI")]
    public void EnterKey_UsesTheSessionsLanguage_AsOneUndoStep()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("    if (x) { old }\r\nend", NewlineKind.CrLf);
            editor.Session.Language = new LanguageDefinition("braces", Indentation: Braces);
            editor.Session.Select(new TextSelection(Anchor: 12, Caret: 17)); // " old " between the braces
            var version = editor.Document.Version.Value;

            editor.Press(Key.Enter);

            const string Expected = "    if (x) {\r\n        \r\n    }\r\nend";
            Assert.AreEqual(Expected, editor.CoreText, "core text");
            Assert.AreEqual(Expected, editor.ViewText, "view text");
            Assert.AreEqual(TextSelection.At(22), editor.Session.Selection, "the caret stands at the end of the indented middle line");
            Assert.AreEqual(22, editor.Editor.TextArea.Caret.Offset, "caret shown by the view");
            Assert.AreEqual(version + 1, editor.Document.Version.Value);
            Assert.AreEqual(1, editor.Document.UndoDepth);

            Assert.IsTrue(editor.Session.Undo());
            Assert.AreEqual("    if (x) { old }\r\nend", editor.CoreText, "one undo restores the selection's text and removes all three lines' changes");
            Assert.AreEqual("    if (x) { old }\r\nend", editor.ViewText);
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void EnterKey_WithoutALanguage_KeepsTheLineIndentation()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("\tif (x) {}");
            editor.Session.Language = null;
            editor.Session.Select(TextSelection.At(9));

            editor.Press(Key.Enter);

            Assert.AreEqual("\tif (x) {\n\t}", editor.CoreText);
            Assert.AreEqual(editor.CoreText, editor.ViewText);
            Assert.AreEqual(TextSelection.At(11), editor.Session.Selection);
            editor.Close();
        });
    }

    /// <summary>Applies the Enter edit to marked text (<see cref="Marked"/>) and returns the result with the caret marked.</summary>
    private static string Enter(string marked, IndentationSettings? rules, string newline = "\n")
    {
        var (text, selection) = Marked.Parse(marked);
        var (edit, caret) = AutoIndent.Newline(Marked.FragmentedSnapshot(text), selection, newline, rules);
        var result = string.Concat(text.AsSpan(0, edit.Range.Start), edit.NewText, text.AsSpan(edit.Range.End));
        return Marked.Format(result, TextSelection.At(caret));
    }
}
