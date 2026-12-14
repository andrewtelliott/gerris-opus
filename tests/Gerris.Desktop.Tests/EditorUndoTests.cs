using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>G-072: the editor's undo and redo keys act on the core document's history, the same one core callers use.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorUndoTests
{
    private static PlatformHotkeyConfiguration Keys => Application.Current!.PlatformSettings!.HotkeyConfiguration;

    [TestMethod]
    public void UiKeysAndCoreCalls_WalkOneSharedHistoryInCommitOrder()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(string.Empty);
            var document = editor.Document;

            // Two steps from the keyboard, then one from another client of the document on its own thread.
            editor.Type("a");
            editor.Type("b");
            Task.Run(() => document.ApplyEdits(document.Version, [TextEdit.Insert(0, "X")])).Wait();
            UiSession.Pump();
            AssertState(editor, "Xab", undoDepth: 3);

            editor.Press(Keys.Undo[0]);
            AssertState(editor, "ab", undoDepth: 2, "the UI undo reverted the other client's edit, the latest step");

            Assert.IsTrue(document.Undo().IsSuccess);
            UiSession.Pump();
            AssertState(editor, "a", undoDepth: 1, "the core undo reverted a keystroke");

            editor.Press(Keys.Redo[0]);
            AssertState(editor, "ab", undoDepth: 2, "the UI redo re-applied the step the core call undid");

            Assert.IsTrue(document.Redo().IsSuccess);
            UiSession.Pump();
            AssertState(editor, "Xab", undoDepth: 3, "the core redo re-applied the step the UI key undid");

            var version = document.Version;
            editor.Press(Keys.Redo[0]);
            Assert.AreEqual(version, document.Version, "nothing is left to redo");
            Assert.IsFalse(document.CanRedo);
            editor.Close();
        });
    }

    [TestMethod]
    public void Undo_OfTypingBackspaceAndCut_RestoresTextAndPutsTheCaretBehindIt()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("hello world");

            editor.Session.Select(new TextSelection(Anchor: 0, Caret: 6));
            editor.Press(Key.Back);
            Assert.AreEqual("world", editor.CoreText);

            editor.Press(Keys.Undo[0]);
            AssertState(editor, "hello world", undoDepth: 0);
            Assert.AreEqual(TextSelection.At(6), editor.Session.Selection, "the caret stands behind the restored text");
            Assert.AreEqual(6, editor.Editor.TextArea.Caret.Offset);
            Assert.IsFalse(editor.Document.IsDirty, "undoing back to the loaded text clears the core's dirty state");

            editor.Press(Keys.Redo[0]);
            AssertState(editor, "world", undoDepth: 1);
            Assert.AreEqual(TextSelection.At(0), editor.Session.Selection);

            editor.Session.SelectAll();
            editor.Press(Keys.Cut[0]);
            editor.Type("x");
            AssertState(editor, "x", undoDepth: 3);

            editor.Press(Keys.Undo[0]);
            editor.Press(Keys.Undo[0]);
            AssertState(editor, "world", undoDepth: 1, "typing and the cut are separate steps");
            Assert.AreEqual(TextSelection.At(5), editor.Session.Selection);
            editor.Close();
        });
    }

    [TestMethod]
    public void EveryPlatformGesture_ForUndoAndRedo_Works()
    {
        UiSession.Run(() =>
        {
            foreach (var undo in Keys.Undo)
            {
                foreach (var redo in Keys.Redo)
                {
                    var editor = new EditorHarness("ab");
                    editor.Type("x");

                    editor.Press(undo);
                    Assert.AreEqual("ab", editor.CoreText, $"undo with {undo}");

                    editor.Press(redo);
                    Assert.AreEqual("xab", editor.CoreText, $"redo with {redo}");
                    Assert.AreEqual("xab", editor.ViewText);
                    editor.Close();
                }
            }
        });
    }

    [TestMethod]
    public void UndoOfACoreBatchWithSeveralEdits_IsOneStepForTheUi()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("a-b-c");
            var document = editor.Document;

            // A replace-all committed through the core as one batch.
            Assert.IsTrue(document.ApplyEdits(document.Version, [TextEdit.Replace(1, 1, "=="), TextEdit.Replace(3, 1, "==")]).IsSuccess);
            UiSession.Pump();
            AssertState(editor, "a==b==c", undoDepth: 1);

            editor.Press(Keys.Undo[0]);
            AssertState(editor, "a-b-c", undoDepth: 0);
            Assert.AreEqual(TextSelection.At(4), editor.Session.Selection, "behind the last restored piece");

            editor.Press(Keys.Redo[0]);
            AssertState(editor, "a==b==c", undoDepth: 1);
            Assert.AreEqual(TextSelection.At(6), editor.Session.Selection);
            editor.Close();
        });
    }

    [TestMethod]
    public void NewEditAfterUndo_DiscardsTheRedoStepForUiAndCoreAlike()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(string.Empty);
            editor.Type("a");
            editor.Type("b");

            editor.Press(Keys.Undo[0]);
            Assert.IsTrue(editor.Document.CanRedo);

            editor.Type("c");
            Assert.IsFalse(editor.Document.CanRedo);
            var version = editor.Document.Version;

            editor.Press(Keys.Redo[0]);
            Assert.IsFalse(editor.Document.Redo().IsSuccess);

            AssertState(editor, "ac", undoDepth: 2);
            Assert.AreEqual(version, editor.Document.Version);
            editor.Close();
        });
    }

    [TestMethod]
    public void UndoWithEmptyHistory_ChangesNothing()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("abc");
            editor.Session.Select(TextSelection.At(2));
            var version = editor.Document.Version;

            editor.Press(Keys.Undo[0]);
            editor.Press(Keys.Redo[0]);

            AssertState(editor, "abc", undoDepth: 0);
            Assert.AreEqual(version, editor.Document.Version);
            Assert.AreEqual(TextSelection.At(2), editor.Session.Selection);
            editor.Close();
        });
    }

    /// <summary>Core and view show <paramref name="text"/>, the one history has <paramref name="undoDepth"/> steps, and AvaloniaEdit keeps none of its own.</summary>
    private static void AssertState(EditorHarness editor, string text, int undoDepth, string because = "")
    {
        Assert.AreEqual(text, editor.CoreText, because);
        Assert.AreEqual(text, editor.ViewText, because);
        Assert.AreEqual(undoDepth, editor.Document.UndoDepth, because);
        Assert.AreEqual(editor.Document.Version, editor.Session.Mirror.Version);
        Assert.IsFalse(editor.Editor.TextArea.Document.UndoStack.CanUndo, "the view has no undo history of its own");
        Assert.IsFalse(editor.Editor.TextArea.Document.UndoStack.CanRedo);
    }
}
