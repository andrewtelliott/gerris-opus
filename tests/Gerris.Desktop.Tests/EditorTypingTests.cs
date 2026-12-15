using Avalonia.Input;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>G-070: typing, Enter, Backspace and Delete on the keyboard edit the core document and show in the view.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorTypingTests
{
    private const string Grinning = "\uD83D\uDE00";

    [TestMethod]
    public void TypeBackspaceDeleteEnterTab_EachKeyIsOneCoreVersionShownInTheView()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("ab");
            editor.Session.Select(TextSelection.At(2));
            var version = editor.Document.Version.Value;

            editor.Type("c");
            AssertText(editor, "abc", caret: 3, ++version);

            editor.Press(Key.Back);
            AssertText(editor, "ab", caret: 2, ++version);

            editor.Press(Key.Left);
            editor.Press(Key.Left);
            editor.Press(Key.Delete);
            AssertText(editor, "b", caret: 0, ++version);

            editor.Press(Key.Enter);
            AssertText(editor, "\nb", caret: 1, ++version);

            editor.Press(Key.Tab);
            AssertText(editor, "\n    b", caret: 5, ++version);

            Assert.AreEqual(5, editor.Document.UndoDepth, "five keystrokes, five undo steps in the core history");
            editor.Close();
        });
    }

    [TestMethod]
    public void KeysWithASelection_ReplaceOrRemoveTheSelectedText()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one two three");

            editor.Session.Select(new TextSelection(Anchor: 4, Caret: 7));
            editor.Type("2");
            AssertText(editor, "one 2 three", caret: 5);

            // Selected with the keyboard, backwards.
            editor.Press(Key.Left, RawInputModifiers.Shift);
            editor.Press(Key.Left, RawInputModifiers.Shift);
            Assert.AreEqual(new TextSelection(Anchor: 5, Caret: 3), editor.Session.Selection);
            editor.Press(Key.Back);
            AssertText(editor, "one three", caret: 3);

            editor.Session.Select(new TextSelection(Anchor: 0, Caret: 4));
            editor.Press(Key.Delete);
            AssertText(editor, "three", caret: 0);

            editor.Session.Select(new TextSelection(Anchor: 1, Caret: 4));
            editor.Press(Key.Enter);
            AssertText(editor, "t\ne", caret: 2);
            editor.Close();
        });
    }

    [TestMethod]
    public void BackspaceAtLineStartAndDeleteAtLineEnd_JoinLinesRemovingTheWholeTerminator()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("ab\r\ncd\r\nef", NewlineKind.CrLf);

            editor.Session.Select(TextSelection.At(4)); // start of "cd"
            editor.Press(Key.Back);
            AssertText(editor, "abcd\r\nef", caret: 2);

            editor.Session.Select(TextSelection.At(4)); // end of "abcd"
            editor.Press(Key.Delete);
            AssertText(editor, "abcdef", caret: 4);
            Assert.AreEqual(1, editor.Document.Snapshot.LineCount);
            Assert.AreEqual(1, editor.Editor.TextArea.Document.LineCount);
            editor.Close();
        });
    }

    [TestMethod]
    public void BackspaceAndDelete_RemoveWholeCharactersNeverHalfOfOne()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("x" + Grinning + "e\u0301y");

            editor.Session.Select(TextSelection.At(3)); // behind the emoji
            editor.Press(Key.Back);
            AssertText(editor, "xe\u0301y", caret: 1);

            editor.Press(Key.Delete); // the letter and its combining mark
            AssertText(editor, "xy", caret: 1);
            editor.Close();
        });
    }

    [TestMethod]
    [DataRow(NewlineKind.Lf, "\n")]
    [DataRow(NewlineKind.CrLf, "\r\n")]
    [DataRow(NewlineKind.Cr, "\r")]
    public void Enter_AsKeyOrAsText_InsertsTheDocumentsOwnLineTerminator(NewlineKind newline, string terminator)
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("ab", newline);
            editor.Session.Select(TextSelection.At(1));

            editor.Press(Key.Enter);
            AssertText(editor, "a" + terminator + "b", caret: 1 + terminator.Length);

            // Platforms that deliver Enter as text send one of these, whatever the document uses.
            editor.TypeWithoutFrame("\r");
            editor.TypeWithoutFrame("\n");
            editor.TypeWithoutFrame("\r\n");
            AssertText(editor, "a" + terminator + terminator + terminator + terminator + "b", caret: 1 + (4 * terminator.Length));
            Assert.AreEqual(5, editor.Document.Snapshot.LineCount);
            editor.Close();
        });
    }

    [TestMethod]
    public void TypingInFrontOfACombiningMark_LeavesTheCaretOnAValidPositionBehindTheTypedText()
    {
        UiSession.Run(() =>
        {
            // The typed letter merges with the mark that follows it; the caret must not stay between the two.
            var editor = new EditorHarness("\u0301z");

            editor.Type("e");
            AssertText(editor, "e\u0301z", caret: 2);

            editor.Type("f");
            AssertText(editor, "e\u0301fz", caret: 3);
            editor.Close();
        });
    }

    [TestMethod]
    public void BackspaceAtTheStartAndDeleteAtTheEnd_ChangeNothing()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("ab");
            var version = editor.Document.Version;

            editor.Press(Key.Back);
            editor.Session.Select(TextSelection.At(2));
            editor.Press(Key.Delete);

            AssertText(editor, "ab", caret: 2);
            Assert.AreEqual(version, editor.Document.Version);
            Assert.IsFalse(editor.Document.CanUndo);
            editor.Close();
        });
    }

    private static void AssertText(EditorHarness editor, string expected, int caret, long? version = null)
    {
        Assert.AreEqual(expected, editor.CoreText, "core text");
        Assert.AreEqual(expected, editor.ViewText, "view text");
        Assert.AreEqual(TextSelection.At(caret), editor.Session.Selection);
        Assert.AreEqual(caret, editor.Editor.TextArea.Caret.Offset, "caret shown by the view");
        if (version is { } expectedVersion)
        {
            Assert.AreEqual(expectedVersion, editor.Document.Version.Value);
        }
    }
}
