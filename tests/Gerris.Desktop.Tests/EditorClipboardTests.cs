using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>G-071: cut, copy and paste through the clipboard seam, driven by the platform's clipboard gestures.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorClipboardTests
{
    private static PlatformHotkeyConfiguration Keys => Application.Current!.PlatformSettings!.HotkeyConfiguration;

    [TestMethod]
    public void CopyThenPaste_RoundTripsTheSelectedTextThroughTheClipboard()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("hello world");
            var version = editor.Document.Version;
            editor.Session.Select(new TextSelection(Anchor: 0, Caret: 5));

            editor.Press(Keys.Copy[0]);

            Assert.AreEqual("hello", editor.Clipboard.Text);
            Assert.AreEqual("hello world", editor.CoreText);
            Assert.AreEqual(version, editor.Document.Version, "copying does not edit");
            Assert.AreEqual(new TextSelection(Anchor: 0, Caret: 5), editor.Session.Selection, "copying keeps the selection");

            editor.Session.Select(TextSelection.At(11));
            editor.Press(Keys.Paste[0]);

            Assert.AreEqual("hello worldhello", editor.CoreText);
            Assert.AreEqual("hello worldhello", editor.ViewText);
            Assert.AreEqual(TextSelection.At(16), editor.Session.Selection);
            Assert.AreEqual(version.Next(), editor.Document.Version, "a paste is one core edit");
            editor.Close();
        });
    }

    [TestMethod]
    public void CutThenPaste_MovesTheTextAndReplacesASelection()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one two three");
            editor.Session.Select(new TextSelection(Anchor: 7, Caret: 3)); // " two", selected backwards

            editor.Press(Keys.Cut[0]);

            Assert.AreEqual(" two", editor.Clipboard.Text);
            Assert.AreEqual("one three", editor.CoreText);
            Assert.AreEqual("one three", editor.ViewText);
            Assert.AreEqual(TextSelection.At(3), editor.Session.Selection);
            Assert.AreEqual(1, editor.Document.UndoDepth, "the cut is one undo step");

            editor.Session.Select(new TextSelection(Anchor: 3, Caret: 9)); // " three"
            editor.Press(Keys.Paste[0]);

            Assert.AreEqual("one two", editor.CoreText);
            Assert.AreEqual("one two", editor.ViewText);
            Assert.AreEqual(TextSelection.At(7), editor.Session.Selection);
            editor.Close();
        });
    }

    [TestMethod]
    public void EveryPlatformGesture_ForCutCopyAndPaste_Works()
    {
        UiSession.Run(() =>
        {
            foreach (var copy in Keys.Copy)
            {
                var editor = new EditorHarness("abc");
                editor.Session.SelectAll();
                editor.Press(copy);
                Assert.AreEqual("abc", editor.Clipboard.Text, $"copy with {copy}");
                editor.Close();
            }

            foreach (var cut in Keys.Cut)
            {
                var editor = new EditorHarness("abc");
                editor.Session.SelectAll();
                editor.Press(cut);
                Assert.AreEqual("abc", editor.Clipboard.Text, $"cut with {cut}");
                Assert.AreEqual(string.Empty, editor.CoreText, $"cut with {cut}");
                editor.Close();
            }

            foreach (var paste in Keys.Paste)
            {
                var editor = new EditorHarness("abc");
                editor.Clipboard.Text = "X";
                editor.Press(paste);
                Assert.AreEqual("Xabc", editor.CoreText, $"paste with {paste}");
                editor.Close();
            }
        });
    }

    [TestMethod]
    public void CopyAndCutWithoutSelection_LeaveClipboardAndTextAlone()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("abc");
            editor.Clipboard.Text = "kept";
            editor.Session.Select(TextSelection.At(1));
            var version = editor.Document.Version;

            editor.Press(Keys.Copy[0]);
            editor.Press(Keys.Cut[0]);

            Assert.AreEqual("kept", editor.Clipboard.Text);
            Assert.AreEqual(0, editor.Clipboard.Writes);
            Assert.AreEqual("abc", editor.CoreText);
            Assert.AreEqual(version, editor.Document.Version);
            editor.Close();
        });
    }

    [TestMethod]
    [DataRow(NewlineKind.Lf, "1\n2\n3\n4")]
    [DataRow(NewlineKind.CrLf, "1\r\n2\r\n3\r\n4")]
    [DataRow(NewlineKind.Cr, "1\r2\r3\r4")]
    public void Paste_ConvertsLineBreaksToTheDocumentsTerminator(NewlineKind newline, string expected)
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(string.Empty, newline);
            editor.Clipboard.Text = "1\n2\r3\r\n4";

            editor.Press(Keys.Paste[0]);

            Assert.AreEqual(expected, editor.CoreText);
            Assert.AreEqual(expected, editor.ViewText);
            Assert.AreEqual(TextSelection.At(expected.Length), editor.Session.Selection);
            Assert.AreEqual(4, editor.Document.Snapshot.LineCount);
            editor.Close();
        });
    }

    [TestMethod]
    public void CopyAndPaste_KeepUnicodeAndLineBreaksExactlyWithinOneDocument()
    {
        const string Text = "caf\u00E9 \uD83D\uDE00\r\ne\u0301\tx";
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Text, NewlineKind.CrLf);
            editor.Session.SelectAll();

            editor.Press(Keys.Copy[0]);
            Assert.AreEqual(Text, editor.Clipboard.Text, "the clipboard receives the text unchanged");

            editor.Session.Select(TextSelection.At(Text.Length));
            editor.Press(Keys.Paste[0]);

            Assert.AreEqual(Text + Text, editor.CoreText);
            Assert.AreEqual(Text + Text, editor.ViewText);
            editor.Close();
        });
    }

    [TestMethod]
    public void EmptyOrRefusingClipboard_PastesNothingAndCutsNothing()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("abc");
            var version = editor.Document.Version;

            editor.Press(Keys.Paste[0]); // the clipboard holds no text
            editor.Clipboard.Text = string.Empty;
            editor.Press(Keys.Paste[0]);
            Assert.AreEqual(version, editor.Document.Version);

            // Held by another process: the write is refused, so the cut must not remove the text.
            editor.Clipboard.Refuses = true;
            editor.Session.SelectAll();
            editor.Press(Keys.Cut[0]);
            editor.Press(Keys.Paste[0]);

            Assert.AreEqual("abc", editor.CoreText);
            Assert.AreEqual(version, editor.Document.Version);
            Assert.AreEqual(new TextSelection(0, 3), editor.Session.Selection);
            editor.Close();
        });
    }

    [TestMethod]
    public void Cut_WhenTheSelectionMovesWhileTheClipboardIsBusy_RemovesNothing()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one two");
            editor.Session.Select(new TextSelection(Anchor: 0, Caret: 3));
            var busy = new TaskCompletionSource();
            editor.Clipboard.Busy = busy;

            editor.Press(Keys.Cut[0]);
            Assert.AreEqual("one two", editor.CoreText, "nothing is removed before the clipboard has the text");

            editor.Session.Select(new TextSelection(Anchor: 4, Caret: 7)); // the user selects something else meanwhile
            busy.SetResult();
            UiSession.Pump();

            Assert.AreEqual("one", editor.Clipboard.Text, "the copy of what was selected stands");
            Assert.AreEqual("one two", editor.CoreText, "but the other selection is not removed in its place");
            editor.Close();
        });
    }

    [TestMethod]
    public void PlatformTextClipboard_OnTheHeadlessPlatformClipboard_RoundTripsText()
    {
        UiSession.RunAsync(async () =>
        {
            var window = new Window();
            window.Show();
            var clipboard = new PlatformTextClipboard(window);

            Assert.IsTrue(await clipboard.SetTextAsync("from Gerris \uD83D\uDE00\r\nline 2"));
            Assert.AreEqual("from Gerris \uD83D\uDE00\r\nline 2", await clipboard.GetTextAsync());

            Assert.IsFalse(await new PlatformTextClipboard(new Border()).SetTextAsync("no window"), "a control outside any window has no clipboard");
            Assert.IsNull(await new PlatformTextClipboard(new Border()).GetTextAsync());
            window.Close();
        });
    }
}
