using Avalonia.Input;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>G-077: go to a 1-based line and column, typed into the Ctrl+G prompt; bad targets are answered, not thrown.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class GoToLineTests
{
    private const string Grinning = "\uD83D\uDE00";

    /// <summary>Lines "ab" (0), "cde" (4), "" (9) and "f" (11); CR LF terminators, none after the last line.</summary>
    private const string CrLfText = "ab\r\ncde\r\n\r\nf";

    [TestMethod]
    [DataRow("12", 12, -1)]
    [DataRow("  12\t", 12, -1)]
    [DataRow("12:5", 12, 5)]
    [DataRow(":12", 12, -1)]
    [DataRow(":12:5", 12, 5)]
    [DataRow(" : 12 : 5 ", 12, 5)]
    [DataRow("007:01", 7, 1)]
    [DataRow("0:0", 0, 0)]
    [DataRow("99999999999999999999", int.MaxValue, -1)]
    [DataRow("2147483648:99999999999999999999999999999999999999999", int.MaxValue, int.MaxValue)]
    public void Parse_LineAndOptionalColumn_AreRead(string input, int line, int column)
    {
        var parsed = GoToLine.Parse(input);

        Assert.IsTrue(parsed.IsSuccess, parsed.ToString());
        Assert.AreEqual(new GoToTarget(line, column < 0 ? null : column), parsed.Value);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow(":")]
    [DataRow("::")]
    [DataRow("::3")]
    [DataRow("12:")]
    [DataRow("1:2:3")]
    [DataRow("abc")]
    [DataRow("12a")]
    [DataRow("1 2")]
    [DataRow("-1")]
    [DataRow("+1")]
    [DataRow("1:-2")]
    [DataRow("1.5")]
    [DataRow("1,2")]
    [DataRow("0x10")]
    [DataRow("1e3")]
    [DataRow("\u0663")]
    public void Parse_MalformedInput_IsAnErrorResult(string input)
    {
        AssertInvalid(GoToLine.Parse(input).Error, "malformed");
    }

    [TestMethod]
    public void Parse_NoInput_IsAnErrorResult()
    {
        AssertInvalid(GoToLine.Parse(null).Error, "malformed");
    }

    [TestMethod]
    [DataRow(1, -1, 0)]
    [DataRow(2, -1, 4)]
    [DataRow(2, 1, 4)]
    [DataRow(2, 3, 6)]
    [DataRow(2, 4, 7)]
    [DataRow(2, 5, 7)]
    [DataRow(2, 6, 7)]
    [DataRow(2, int.MaxValue, 7)]
    [DataRow(3, -1, 9)]
    [DataRow(3, 7, 9)]
    [DataRow(4, 1, 11)]
    [DataRow(4, 2, 12)]
    [DataRow(4, 99, 12)]
    public void GoTo_ValidTarget_PlacesABareCaretAndClampsTheColumnToTheLineText(int line, int column, int expected)
    {
        UiSession.Run(() =>
        {
            using var session = Session(CrLfText, NewlineKind.CrLf);
            session.Select(new TextSelection(Anchor: 1, Caret: 5));

            var moved = session.GoTo(line, column < 0 ? null : column);

            Assert.IsTrue(moved.IsSuccess, moved.ToString());
            Assert.AreEqual(expected, moved.Value);
            Assert.AreEqual(TextSelection.At(expected), session.Selection, "a bare caret: the earlier selection is gone");
        });
    }

    [TestMethod]
    public void GoTo_ColumnInsideACharacter_SnapsToTheCharacterStart()
    {
        UiSession.Run(() =>
        {
            // x (0), a surrogate pair (1-2), e with a combining acute (3-4), y (5), on the second line.
            const string line = "x" + Grinning + "e\u0301y";
            using var session = Session("first\n" + line);
            var stops = new List<int>();

            for (var column = 1; column <= 8; column++)
            {
                stops.Add(session.GoTo(2, column).Value - 6);
            }

            CollectionAssert.AreEqual(new[] { 0, 1, 1, 3, 3, 5, 6, 6 }, stops, "columns 3 and 5 fall inside a character; 8 is past the end");
        });
    }

    [TestMethod]
    public void GoTo_EmptyDocumentAndTrailingTerminator_HaveOneMoreLineThanTerminators()
    {
        UiSession.Run(() =>
        {
            using var empty = Session(string.Empty);
            Assert.AreEqual(0, empty.GoTo(1).Value);
            Assert.AreEqual(0, empty.GoTo(1, 5).Value);
            AssertInvalid(empty.GoTo(2).Error, "line_out_of_range");

            using var terminated = Session("a\n");
            Assert.AreEqual(2, terminated.GoTo(2).Value, "the empty line after the last terminator is a line");
            Assert.AreEqual(2, terminated.GoTo(2, 3).Value);
            AssertInvalid(terminated.GoTo(3).Error, "line_out_of_range");
        });
    }

    [TestMethod]
    [DataRow(0, -1, "line_out_of_range")]
    [DataRow(-5, -1, "line_out_of_range")]
    [DataRow(5, -1, "line_out_of_range")]
    [DataRow(5, 1, "line_out_of_range")]
    [DataRow(int.MaxValue, -1, "line_out_of_range")]
    [DataRow(int.MinValue, int.MinValue, "line_out_of_range")]
    [DataRow(1, 0, "column_out_of_range")]
    [DataRow(4, int.MinValue, "column_out_of_range")]
    public void GoTo_TargetOutsideTheDocument_IsAnErrorResultAndLeavesTheSelection(int line, int column, string reason)
    {
        UiSession.Run(() =>
        {
            using var session = Session(CrLfText, NewlineKind.CrLf);
            var selection = new TextSelection(Anchor: 1, Caret: 5);
            session.Select(selection);
            var changes = 0;
            session.SelectionChanged += () => changes++;

            // -1 stands for "no column" except where the case is about the column itself.
            var moved = session.GoTo(line, column == -1 ? null : column);

            AssertInvalid(moved.Error, reason);
            Assert.AreEqual(selection, session.Selection);
            Assert.AreEqual(0, changes, "nothing moved, so nothing is announced");
        });
    }

    [TestMethod]
    public void Prompt_CtrlGTypeEnter_NavigatesClosesAndReturnsTheKeyboardToTheText()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one\ntwo\nthree");
            var prompt = editor.Editor.GoToLinePrompt;
            Assert.IsFalse(prompt.IsOpen);

            OpenPrompt(editor);
            Assert.IsTrue(prompt.IsOpen);

            editor.Type(" 3:2 ");
            Assert.AreEqual(" 3:2 ", prompt.Input.Text, "typing goes to the prompt");
            Assert.AreEqual("one\ntwo\nthree", editor.CoreText, "and not into the document");

            editor.Press(Key.Enter);
            UiSession.Pump();

            Assert.IsFalse(prompt.IsOpen);
            Assert.AreEqual(TextSelection.At(9), editor.Session.Selection);
            Assert.AreEqual(9, editor.Editor.TextArea.Caret.Offset, "the view shows the caret on the target");
            Assert.AreEqual("one\ntwo\nthree", editor.CoreText, "Enter in the prompt is not a line break in the document");

            editor.Type("X");
            Assert.AreEqual("one\ntwo\ntXhree", editor.CoreText, "the keyboard is back in the text, at the target");
            editor.Close();
        });
    }

    [TestMethod]
    public void Prompt_InvalidInput_ShowsWhyInlineAndStaysOpenUntilCorrected()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one\ntwo\nthree");
            var prompt = editor.Editor.GoToLinePrompt;
            editor.Session.Select(TextSelection.At(5));
            OpenPrompt(editor);
            Assert.IsFalse(prompt.Error.IsVisible);

            editor.Type("3x");
            editor.Press(Key.Enter);
            AssertRefused(GoToLine.Parse("3x").Error!.Message);

            prompt.Input.Text = "99999999999999999999";
            Assert.IsFalse(prompt.Error.IsVisible, "the message goes away as soon as the input changes");
            editor.Press(Key.Enter);
            AssertRefused(editor.Session.GoTo(4).Error!.Message);

            prompt.Input.Text = "2:0";
            editor.Press(Key.Enter);
            AssertRefused(editor.Session.GoTo(2, 0).Error!.Message);

            prompt.Input.Text = "2:99";
            editor.Press(Key.Enter);
            UiSession.Pump();
            Assert.IsFalse(prompt.IsOpen);
            Assert.AreEqual(TextSelection.At(7), editor.Session.Selection, "past the end of 'two' is its end");
            editor.Close();

            void AssertRefused(string message)
            {
                UiSession.Pump();
                Assert.IsTrue(prompt.IsOpen, "a refused target keeps the prompt open");
                Assert.IsTrue(prompt.Error.IsVisible);
                Assert.AreEqual(message, prompt.Error.Text);
                Assert.AreEqual(TextSelection.At(5), editor.Session.Selection, "no navigation");
                Assert.AreEqual("one\ntwo\nthree", editor.CoreText);
            }
        });
    }

    [TestMethod]
    public void Prompt_Escape_ClosesWithoutNavigatingAndForgetsTheInput()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one\ntwo\nthree");
            var prompt = editor.Editor.GoToLinePrompt;
            editor.Session.Select(new TextSelection(Anchor: 1, Caret: 5));
            OpenPrompt(editor);

            editor.Type("nonsense");
            editor.Press(Key.Enter);
            editor.Type("3");
            editor.Press(Key.Escape);
            UiSession.Pump();

            Assert.IsFalse(prompt.IsOpen);
            Assert.AreEqual(new TextSelection(Anchor: 1, Caret: 5), editor.Session.Selection, "Escape does not navigate");
            Assert.IsTrue(editor.Editor.TextArea.IsFocused, "the keyboard is back in the text");

            OpenPrompt(editor);
            Assert.IsTrue(prompt.IsOpen);
            Assert.AreEqual(string.Empty, prompt.Input.Text ?? string.Empty, "a reopened prompt starts empty");
            Assert.IsFalse(prompt.Error.IsVisible, "and without the earlier message");
            editor.Close();
        });
    }

    [TestMethod]
    public void Prompt_TargetBelowTheViewport_IsScrolledIntoView()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(string.Join('\n', Enumerable.Range(1, 500).Select(number => $"line {number}")));
            var view = editor.Editor.TextArea.TextView;
            UiSession.Pump();
            Assert.AreEqual(0d, view.VerticalOffset);

            OpenPrompt(editor);
            editor.Type("400");
            editor.Press(Key.Enter);
            UiSession.Pump();

            Assert.AreEqual(399, editor.Document.Snapshot.GetLineIndex(editor.Session.Selection.Caret));
            var top = 399 * view.DefaultLineHeight;
            Assert.IsGreaterThan(0d, view.VerticalOffset, "the view scrolled");
            Assert.IsTrue(
                top >= view.VerticalOffset && top + view.DefaultLineHeight <= view.VerticalOffset + view.Bounds.Height,
                $"line 400 (top {top}) lies inside the viewport ({view.VerticalOffset} + {view.Bounds.Height})");
            editor.Close();
        });
    }

    [TestMethod]
    public void Prompt_WithoutADocument_DoesNotOpen()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("text");
            editor.Editor.CloseDocument();

            editor.Editor.GoToLinePrompt.ShowPrompt();
            UiSession.Pump();

            Assert.IsFalse(editor.Editor.GoToLinePrompt.IsOpen);
            editor.Close();
        });
    }

    /// <summary>Ctrl+G in the text, then the frame in which the prompt's content is laid out and takes the keyboard.</summary>
    private static void OpenPrompt(EditorHarness editor)
    {
        editor.Press(Key.G, RawInputModifiers.Control);
        UiSession.Pump();
        Assert.IsTrue(editor.Editor.GoToLinePrompt.Input.IsFocused, "the prompt's text box takes the keyboard");
    }

    private static EditorSession Session(string text, NewlineKind newline = NewlineKind.Lf) =>
        new(new Document(TextBuffer.FromText(text), new DocumentFormat(TextEncodingKind.Utf8, newline)), new FakeClipboard());

    private static void AssertInvalid(OperationError? error, string reason)
    {
        Assert.IsNotNull(error, "an error result was expected");
        Assert.AreEqual(ErrorCodes.InvalidArgument, error.Code);
        Assert.AreEqual(reason, error.Details?["reason"]);
        Assert.IsFalse(string.IsNullOrWhiteSpace(error.Message), "the message is what the prompt shows");
    }
}
