using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-076: duplicate and delete of the lines a selection touches. Cases use <see cref="Marked"/> notation:
/// <c>|</c> caret, <c>^</c> anchor.
/// </summary>
[TestClass]
public sealed class LineCommandsTests
{
    private static PlatformHotkeyConfiguration Keys => Application.Current!.PlatformSettings!.HotkeyConfiguration;

    [TestMethod]
    [DataRow("a|b\ncd\n", "\n", "ab\na|b\ncd\n", DisplayName = "first line: the copy goes below and the caret keeps its column on the copy")]
    [DataRow("ab\nc|d\nef", "\n", "ab\ncd\nc|d\nef", DisplayName = "middle line")]
    [DataRow("ab\nc|d", "\n", "ab\ncd\nc|d", DisplayName = "last line without terminator: the document's newline goes between")]
    [DataRow("ab\nc|d", "\r\n", "ab\ncd\r\nc|d", DisplayName = "last line without terminator in a CR LF document")]
    [DataRow("ab\nc|d", "\r", "ab\ncd\rc|d", DisplayName = "last line without terminator in a CR document")]
    [DataRow("a|b", "\n", "ab\na|b", DisplayName = "single-line document")]
    [DataRow("|", "\n", "\n|", DisplayName = "empty document gains an empty line")]
    [DataRow("ab\n|", "\r\n", "ab\n\r\n|", DisplayName = "empty last line")]
    [DataRow("a\r|", "\n", "a\r\r|", DisplayName = "empty last line behind a lone CR: the separator must not fuse into CR LF")]
    [DataRow("a|b\r\ncd", "\n", "ab\r\na|b\r\ncd", DisplayName = "a CR LF line keeps CR LF in an LF document")]
    [DataRow("x\ra|b\ry", "\r\n", "x\rab\ra|b\ry", DisplayName = "a CR line keeps CR in a CR LF document")]
    [DataRow("a\r\n^b\rc|\nd", "\r\n", "a\r\nb\rc\n^b\rc|\nd", DisplayName = "mixed terminators inside the block are copied as they are")]
    [DataRow("a^b\ncd\ne|f\ngh", "\n", "ab\ncd\nef\na^b\ncd\ne|f\ngh", DisplayName = "the selection moves onto the copy of the block")]
    [DataRow("a|b\ncd^\nef", "\n", "ab\ncd\na|b\ncd^\nef", DisplayName = "backward selection keeps its direction")]
    [DataRow("^ab\n|cd\n", "\n", "ab\n^ab\n|cd\n", DisplayName = "selection ending at column 0 does not touch that line")]
    [DataRow("ab\n^cd|", "\n", "ab\ncd\n^cd|", DisplayName = "whole last line selected")]
    [DataRow("ab\n|cd\n", "\n", "ab\ncd\n|cd\n", DisplayName = "a bare caret at column 0 touches its own line")]
    public void Duplicate_Cases(string before, string newline, string after)
    {
        var (text, selection) = Marked.Parse(before);

        Assert.AreEqual(Show(after), Show(Apply(text, LineCommands.Duplicate(Marked.Snapshot(text), selection, newline))));
        Assert.AreEqual(
            Show(after),
            Show(Apply(text, LineCommands.Duplicate(Marked.FragmentedSnapshot(text), selection, newline))),
            "the same text stored in one-unit pieces");
    }

    [TestMethod]
    [DataRow("a|b\ncd\nef", "|cd\nef", DisplayName = "first line goes with its terminator")]
    [DataRow("ab\nc|d\nef", "ab\n|ef", DisplayName = "middle line")]
    [DataRow("ab\r\ncd\ne|f", "ab\r\n|cd", DisplayName = "last line: the terminator in front of it goes, the one before stays as it is")]
    [DataRow("ab\r\nc|d", "|ab", DisplayName = "last line behind CR LF: both units of the terminator go")]
    [DataRow("ab\rc|d", "|ab", DisplayName = "last line behind a lone CR")]
    [DataRow("ab\ncd\n|", "ab\n|cd", DisplayName = "empty last line: the final terminator goes")]
    [DataRow("a|b", "|", DisplayName = "single-line document becomes empty")]
    [DataRow("a|b\n", "|", DisplayName = "the only terminated line")]
    [DataRow("a\r^b\r\nc\nd|\re", "a\r|e", DisplayName = "mixed terminators: each removed line takes its own, the others are untouched")]
    [DataRow("a\r\nb|\rc\nd", "a\r\n|c\nd", DisplayName = "a CR line between CR LF and LF lines")]
    [DataRow("ab\n^cd\n|ef", "ab\n|ef", DisplayName = "selection ending at column 0 does not touch that line")]
    [DataRow("^ab\n|", "|", DisplayName = "selection ending at column 0 of the empty last line")]
    [DataRow("a^b\ncd\ne|f\ngh", "|gh", DisplayName = "every touched line goes")]
    [DataRow("ab\nc|d\ne^f", "|ab", DisplayName = "backward selection through the last line")]
    [DataRow("^ab\ncd|", "|", DisplayName = "everything selected")]
    [DataRow("ab\n|cd\nef", "ab\n|ef", DisplayName = "a bare caret at column 0 touches its own line")]
    public void Delete_Cases(string before, string after)
    {
        var (text, selection) = Marked.Parse(before);

        Assert.AreEqual(Show(after), Show(Apply(text, LineCommands.Delete(Marked.Snapshot(text), selection))));
        Assert.AreEqual(
            Show(after),
            Show(Apply(text, LineCommands.Delete(Marked.FragmentedSnapshot(text), selection))),
            "the same text stored in one-unit pieces");
    }

    [TestMethod]
    public void Delete_InAnEmptyDocument_IsNoEdit()
    {
        Assert.IsNull(LineCommands.Delete(Marked.Snapshot(string.Empty), TextSelection.At(0)));
    }

    [TestMethod]
    [TestCategory("UI")]
    public void ShiftAltDown_DuplicatesTheTouchedLinesAsOneUndoStepAndSelectsTheCopy()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one\r\ntwo\nthree", NewlineKind.CrLf);
            editor.Session.Select(new TextSelection(Anchor: 1, Caret: 7));

            editor.Press(Key.Down, RawInputModifiers.Shift | RawInputModifiers.Alt);

            AssertState(editor, "one\r\ntwo\none\r\ntwo\nthree", undoDepth: 1);
            Assert.AreEqual(new TextSelection(Anchor: 10, Caret: 16), editor.Session.Selection);
            Assert.AreEqual("ne\r\ntw", editor.Editor.TextArea.Selection.GetText(), "the view shows the selection on the copy");
            Assert.AreEqual(16, editor.Editor.TextArea.Caret.Offset);

            editor.Press(Keys.Undo[0]);
            AssertState(editor, "one\r\ntwo\nthree", undoDepth: 0);
            Assert.IsFalse(editor.Document.IsDirty);

            editor.Press(Keys.Redo[0]);
            AssertState(editor, "one\r\ntwo\none\r\ntwo\nthree", undoDepth: 1);
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void ShiftAltDown_OnTheUnterminatedLastLine_SeparatesTheCopyWithTheDocumentsNewline()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one\nlast", NewlineKind.CrLf);
            editor.Session.Select(TextSelection.At(6));

            editor.Press(Key.Down, RawInputModifiers.Shift | RawInputModifiers.Alt);

            AssertState(editor, "one\nlast\r\nlast", undoDepth: 1);
            Assert.AreEqual(TextSelection.At(12), editor.Session.Selection);
            Assert.AreEqual(12, editor.Editor.TextArea.Caret.Offset);

            editor.Press(Keys.Undo[0]);
            AssertState(editor, "one\nlast", undoDepth: 0);
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void CommandShiftK_DeletesTheTouchedLinesAsOneUndoStep()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one\r\ntwo\nthree\rfour");
            editor.Session.Select(new TextSelection(Anchor: 12, Caret: 6));

            PressDelete(editor);

            AssertState(editor, "one\r\nfour", undoDepth: 1);
            Assert.AreEqual(TextSelection.At(5), editor.Session.Selection);
            Assert.AreEqual(5, editor.Editor.TextArea.Caret.Offset);
            Assert.IsTrue(editor.Editor.TextArea.Selection.IsEmpty);

            // The last line: the CR LF in front of it goes with it.
            PressDelete(editor);
            AssertState(editor, "one", undoDepth: 2);
            Assert.AreEqual(TextSelection.At(0), editor.Session.Selection);

            editor.Press(Keys.Undo[0]);
            AssertState(editor, "one\r\nfour", undoDepth: 1);
            editor.Press(Keys.Undo[0]);
            AssertState(editor, "one\r\ntwo\nthree\rfour", undoDepth: 0);
            editor.Close();
        });
    }

    [TestMethod]
    [TestCategory("UI")]
    public void CommandShiftK_InAnEmptyDocument_CommitsNothing()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(string.Empty);
            var version = editor.Document.Version;

            PressDelete(editor);

            AssertState(editor, string.Empty, undoDepth: 0);
            Assert.AreEqual(version, editor.Document.Version);
            Assert.IsFalse(editor.Document.IsDirty);
            editor.Close();
        });
    }

    /// <summary>Shift+K with the platform's command modifier (key and raw modifiers share their bit values).</summary>
    private static void PressDelete(EditorHarness editor) =>
        editor.Press(Key.K, (RawInputModifiers)(int)(Keys.CommandModifiers | KeyModifiers.Shift));

    private static void AssertState(EditorHarness editor, string text, int undoDepth)
    {
        Assert.AreEqual(Show(text), Show(editor.CoreText));
        Assert.AreEqual(Show(text), Show(editor.ViewText));
        Assert.AreEqual(undoDepth, editor.Document.UndoDepth);
        Assert.AreEqual(editor.Document.Version, editor.Session.Mirror.Version);
    }

    /// <summary>The marked text after <paramref name="command"/>, or just a caret at 0 over the unchanged text when there is no edit (only an empty document).</summary>
    private static string Apply(string text, LineCommand? command)
    {
        if (command is not { } line)
        {
            return Marked.Format(text, TextSelection.At(0));
        }

        var edit = line.Edit;
        return Marked.Format(text.Remove(edit.Range.Start, edit.Range.Length).Insert(edit.Range.Start, edit.NewText), line.Selection);
    }

    /// <summary>Terminators spelled out, so a failure message tells CR from LF.</summary>
    private static string Show(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}
