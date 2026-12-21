using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>G-068: the editor control shows a mirror of the authoritative core document; edits flow core-first in both directions.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorBufferTests
{
    [TestMethod]
    public void TypedText_IsCommittedToCoreOnceAndReplayedIntoTheView()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("hello");
            editor.Session.Select(TextSelection.At(5));
            var coreChanges = new List<DocumentChange>();
            editor.Document.Changed += coreChanges.Add;
            var viewChanges = 0;
            editor.Editor.TextArea.Document.Changed += (_, _) => viewChanges++;
            var before = editor.Document.Version;

            editor.Type("!");
            UiSession.Pump(); // an echo back into the core would be queued work; run it so it cannot hide

            Assert.AreEqual("hello!", editor.CoreText);
            Assert.AreEqual("hello!", editor.ViewText);
            Assert.AreEqual(before.Next(), editor.Document.Version, "one keystroke is exactly one core version");
            Assert.HasCount(1, coreChanges);
            Assert.AreEqual(TextEdit.Insert(5, "!"), coreChanges[0].Edits.Single());
            Assert.AreEqual(1, viewChanges, "the view received the edit once, as its replay");
            Assert.AreEqual(6, editor.Editor.TextArea.Caret.Offset);
            Assert.AreEqual(editor.Document.Version, editor.Session.Mirror.Version);
            editor.Close();
        });
    }

    [TestMethod]
    public void CoreEditFromAnotherThread_IsReplayedOnTheUiThreadWithoutEcho()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("hello");
            editor.Session.Select(TextSelection.At(5));
            var replayThreads = new List<int>();
            editor.Editor.TextArea.Document.Changed += (_, _) => replayThreads.Add(Environment.CurrentManagedThreadId);
            var before = editor.Document.Version;

            // An MCP client edits the same document on its own thread.
            Task.Run(() => editor.Document.ApplyEdits(before, [TextEdit.Insert(0, "// agent\n")])).Wait();

            Assert.AreEqual("hello", editor.ViewText, "the control's document is never written from another thread");
            UiSession.Pump();

            Assert.AreEqual("// agent\nhello", editor.ViewText);
            Assert.AreEqual("// agent\nhello", editor.CoreText);
            CollectionAssert.AreEqual(new[] { Environment.CurrentManagedThreadId }, replayThreads);
            Assert.AreEqual(before.Next(), editor.Document.Version, "showing a core edit must not create another core edit");
            Assert.AreEqual(14, editor.Editor.TextArea.Caret.Offset, "the caret stays on the text it was on");
            editor.Close();
        });
    }

    [TestMethod]
    public void TypingRightAfterAnUnreplayedBackgroundEdit_UsesTheCurrentTextAndLosesNothing()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("ab");
            editor.Session.Select(TextSelection.At(1));

            // The background edit is committed but its replay is still queued when the key arrives.
            Task.Run(() => editor.Document.ApplyEdits(editor.Document.Version, [TextEdit.Insert(0, "123")])).Wait();
            editor.Type("x");

            Assert.AreEqual("123axb", editor.CoreText);
            Assert.AreEqual("123axb", editor.ViewText);
            Assert.AreEqual(5, editor.Session.Selection.Caret);
            editor.Close();
        });
    }

    [TestMethod]
    public void TypingWhileAnotherThreadKeepsEditing_ConvergesWithEveryKeystrokeInOrder()
    {
        const int AgentEdits = 2000;
        const int Keystrokes = 2000;
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("[]");
            editor.Session.Select(TextSelection.At(1));
            using var agentStarted = new ManualResetEventSlim();
            var agent = Task.Run(() =>
            {
                for (var i = 0; i < AgentEdits; i++)
                {
                    while (!editor.Document.ApplyEdits(editor.Document.Version, [TextEdit.Insert(0, "#\n")]).IsSuccess)
                    {
                        // Lost the race for this version against a keystroke; take the next one.
                    }

                    agentStarted.Set();
                }
            });
            Assert.IsTrue(agentStarted.Wait(TimeSpan.FromSeconds(30)));

            var typed = new StringBuilder();
            for (var i = 0; i < Keystrokes; i++)
            {
                var key = (char)('a' + (i % 26));
                typed.Append(key);
                Assert.IsTrue(editor.Session.InsertText(key.ToString()), $"keystroke {i} was dropped");
            }

            Assert.IsTrue(agent.Wait(TimeSpan.FromSeconds(30)));
            UiSession.Pump();

            var expected = string.Concat(Enumerable.Repeat("#\n", AgentEdits)) + "[" + typed + "]";
            Assert.AreEqual(expected, editor.CoreText);
            Assert.AreEqual(expected, editor.ViewText);
            Assert.AreEqual(expected.Length - 1, editor.Editor.TextArea.Caret.Offset);
            editor.Close();
        });
    }

    [TestMethod]
    public void CoreUndoRedoAndReload_AreReplayedIntoTheView()
    {
        using var temp = TempWorkspace.Create();
        var path = temp.WriteText("notes.txt", "one\ntwo\n");
        UiSession.Run(() =>
        {
            var registry = new DocumentRegistry(WorkspaceRoot.Open(temp.Root).Value);
            var open = registry.Open("notes.txt").Value;
            var editor = new EditorHarness(open.Document);
            editor.Type("X");
            Assert.AreEqual("Xone\ntwo\n", editor.ViewText);

            Assert.IsTrue(open.Document.Undo().IsSuccess);
            UiSession.Pump();
            Assert.AreEqual("one\ntwo\n", editor.ViewText);

            Assert.IsTrue(open.Document.Redo().IsSuccess);
            UiSession.Pump();
            Assert.AreEqual("Xone\ntwo\n", editor.ViewText);

            File.WriteAllText(path, "rewritten on disk\n");
            Assert.IsTrue(registry.Reload(open.Id, discardChanges: true).IsSuccess);
            UiSession.Pump();
            Assert.AreEqual("rewritten on disk\n", editor.ViewText);
            Assert.AreEqual(open.Document.Version, editor.Session.Mirror.Version);
            editor.Close();
        });
    }

    [TestMethod]
    public void Keystroke_InLargeDocument_ReplaysOnlyTheEditAndNeverCopiesTheText()
    {
        const int Keystrokes = 32;
        var text = string.Concat(Enumerable.Repeat("0123456789abcdef0123456789abcde\n", 1 << 17)); // 4 Mi chars = 8 MiB of UTF-16
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(text);
            var middle = text.Length / 2;
            editor.Session.Select(TextSelection.At(middle));
            var replays = new List<(int Removed, int Inserted)>();
            editor.Editor.TextArea.Document.Changed += (_, change) => replays.Add((change.RemovalLength, change.InsertionLength));
            editor.Type("x"); // first use pays for one-time setup, which is not what is measured

            // Input, core commit, replay and caret update; frames are left out because rendering the viewport
            // allocates megabytes of its own whatever the document size.
            var largestKeystroke = 0L;
            for (var i = 0; i < Keystrokes; i++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                editor.TypeWithoutFrame("x");
                largestKeystroke = Math.Max(largestKeystroke, GC.GetAllocatedBytesForCurrentThread() - before);
            }

            CollectionAssert.AreEqual(Enumerable.Repeat((0, 1), Keystrokes + 1).ToList(), replays, "each replay inserts the one typed character");
            Assert.IsLessThan(text.Length / 4, largestKeystroke, "a keystroke allocated an eighth of the text's size or more: something copies the document");
            Assert.AreEqual(text.Length + Keystrokes + 1, editor.Document.Snapshot.Length);
            Assert.AreEqual(text.Length + Keystrokes + 1, editor.Editor.TextArea.Document.TextLength);
            Assert.AreEqual(
                editor.Document.Snapshot.GetText(middle - 8, Keystrokes + 17),
                editor.Editor.TextArea.Document.GetText(middle - 8, Keystrokes + 17));
            editor.Close();
        });
    }

    [TestMethod]
    public void AvaloniaEditOwnEditingAndUndo_CannotChangeTheMirror()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("hello");
            editor.Session.Select(new TextSelection(0, 5));
            editor.Type("bye");
            var area = editor.Editor.TextArea;
            var version = editor.Document.Version;

            // Entry points through which the control would normally edit its own document.
            editor.Session.Select(new TextSelection(0, 3));
            area.Selection.ReplaceSelectionWithText("direct");
            AvaloniaEdit.ApplicationCommands.Undo.Execute(null, area);
            AvaloniaEdit.ApplicationCommands.Delete.Execute(null, area);
            AvaloniaEdit.ApplicationCommands.Paste.Execute(null, area);
            UiSession.Pump();

            Assert.AreEqual("bye", editor.ViewText);
            Assert.AreEqual("bye", editor.CoreText);
            Assert.AreEqual(version, editor.Document.Version);
            Assert.IsFalse(area.Document.UndoStack.CanUndo, "the control keeps no undo history of its own");
            Assert.AreEqual(1, editor.Document.UndoDepth, "the history is the core document's");
            editor.Close();
        });
    }

    [TestMethod]
    public void OpenAnotherDocument_DetachesFromTheFirst()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("first");
            var first = editor.Document;
            var second = new Document(TextBuffer.FromText("second"), DocumentFormat.Default);

            editor.Editor.Open(second, LoadMode.Normal);
            first.ApplyEdits(first.Version, [TextEdit.Insert(0, "late ")]);
            editor.Type(">");
            UiSession.Pump();

            Assert.AreEqual(">second", editor.ViewText);
            Assert.AreEqual(">second", second.Snapshot.GetText());
            Assert.AreEqual("late first", first.Snapshot.GetText());

            editor.Editor.CloseDocument();
            editor.Type("ignored");
            Assert.AreEqual(string.Empty, editor.ViewText);
            Assert.AreEqual(">second", second.Snapshot.GetText());
            editor.Close();
        });
    }

    [TestMethod]
    [DataRow(0, "XY", 6, DisplayName = "insertion before the caret shifts it")]
    [DataRow(4, "XY", 6, DisplayName = "insertion at the caret goes in front of it")]
    [DataRow(5, "XY", 4, DisplayName = "insertion after the caret leaves it")]
    public void SelectionAfter_ForeignInsertion_KeepsTheCaretOnItsText(int at, string inserted, int expected)
    {
        Assert.AreEqual(TextSelection.At(expected), TextSelection.At(4).After([TextEdit.Insert(at, inserted)]));
    }

    [TestMethod]
    public void SelectionAfter_ForeignBatch_MapsEachEndThroughAllEdits()
    {
        // "0123456789": delete "01", replace "456" (which contains the caret) by "x", insert after the anchor.
        var selection = new TextSelection(Anchor: 8, Caret: 5);
        var edits = new[] { TextEdit.Delete(0, 2), TextEdit.Replace(4, 3, "x"), TextEdit.Insert(9, "tail") };

        Assert.AreEqual(new TextSelection(Anchor: 4, Caret: 3), selection.After(edits));
    }
}
