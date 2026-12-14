using Avalonia;
using Avalonia.Input;
using AvaloniaEdit.Editing;
using Gerris.Core.Documents;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>G-069: keys and the view drive one selection, kept on valid positions and shown by the control.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorSelectionTests
{
    private const string Grinning = "\uD83D\uDE00";

    [TestMethod]
    public void ArrowKeys_StepOverWholeCharactersAndShiftExtendsTheOneSelection()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("a" + Grinning + "\r\nb");
            var area = editor.Editor.TextArea;
            var stops = new List<int>();

            for (var i = 0; i < 5; i++)
            {
                editor.Press(Key.Right);
                stops.Add(editor.Session.Selection.Caret);
                Assert.IsTrue(editor.Session.Selection.IsEmpty);
                Assert.AreEqual(editor.Session.Selection.Caret, area.Caret.Offset, "the view shows the caret where the session has it");
            }

            CollectionAssert.AreEqual(new[] { 1, 3, 5, 6, 6 }, stops, "never inside the surrogate pair (2) or between CR and LF (4)");

            editor.Press(Key.Left, RawInputModifiers.Shift);
            editor.Press(Key.Left, RawInputModifiers.Shift);

            Assert.AreEqual(new TextSelection(Anchor: 6, Caret: 3), editor.Session.Selection);
            Assert.AreEqual(3, area.Caret.Offset);
            Assert.AreEqual(3, area.Selection.SurroundingSegment.Offset);
            Assert.AreEqual(6, area.Selection.SurroundingSegment.EndOffset);

            editor.Press(Key.Left);
            Assert.AreEqual(TextSelection.At(3), editor.Session.Selection, "Left without Shift collapses to the start of the selection");
            Assert.IsTrue(area.Selection.IsEmpty);
            editor.Close();
        });
    }

    [TestMethod]
    public void PlatformGestures_SelectAllWordLineAndDocumentMoves()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("one two\nthree four");
            var keys = Application.Current!.PlatformSettings!.HotkeyConfiguration;
            var word = (RawInputModifiers)(int)keys.WholeWordTextActionModifiers;

            editor.Press(keys.SelectAll[0]);
            Assert.AreEqual(new TextSelection(0, 18), editor.Session.Selection);

            editor.Press(keys.MoveCursorToTheStartOfDocument[0]);
            editor.Press(Key.Right, word);
            Assert.AreEqual(TextSelection.At(3), editor.Session.Selection);

            editor.Press(Key.Right, word | RawInputModifiers.Shift);
            Assert.AreEqual(new TextSelection(3, 7), editor.Session.Selection);

            editor.Press(keys.MoveCursorToTheEndOfDocument[0]);
            Assert.AreEqual(TextSelection.At(18), editor.Session.Selection);

            editor.Press(keys.MoveCursorToTheStartOfLineWithSelection[0]);
            Assert.AreEqual(new TextSelection(18, 8), editor.Session.Selection);

            editor.Press(Key.Up);
            Assert.AreEqual(TextSelection.At(0), editor.Session.Selection);

            editor.Press(keys.MoveCursorToTheEndOfLine[0]);
            editor.Press(Key.Down, RawInputModifiers.Shift);
            Assert.AreEqual(new TextSelection(7, 15), editor.Session.Selection);
            Assert.AreEqual(15, editor.Editor.TextArea.Caret.Offset);
            editor.Close();
        });
    }

    [TestMethod]
    public void KeyMap_WithMacModifiers_MapsCommandAndOptionGestures()
    {
        UiSession.Run(() =>
        {
            var keys = Application.Current!.PlatformSettings!.HotkeyConfiguration;
            var (command, word) = (keys.CommandModifiers, keys.WholeWordTextActionModifiers);
            var lineStart = new KeyGesture(Key.Left, KeyModifiers.Meta);
            var lineStartSelecting = new KeyGesture(Key.Left, KeyModifiers.Meta | KeyModifiers.Shift);
            try
            {
                // What Avalonia configures on macOS: Command is the command key, Option moves by word, Cmd+Left is line start.
                keys.CommandModifiers = KeyModifiers.Meta;
                keys.WholeWordTextActionModifiers = KeyModifiers.Alt;
                keys.MoveCursorToTheStartOfLine.Add(lineStart);
                keys.MoveCursorToTheStartOfLineWithSelection.Add(lineStartSelecting);

                Assert.AreEqual(CaretMotion.WordRight, EditorKeyMap.Motion(Pressed(Key.Right, KeyModifiers.Alt), keys, out var extend));
                Assert.IsFalse(extend);
                Assert.AreEqual(CaretMotion.WordLeft, EditorKeyMap.Motion(Pressed(Key.Left, KeyModifiers.Alt | KeyModifiers.Shift), keys, out extend));
                Assert.IsTrue(extend);
                Assert.AreEqual(CaretMotion.LineStart, EditorKeyMap.Motion(Pressed(Key.Left, KeyModifiers.Meta), keys, out extend));
                Assert.IsFalse(extend);
                Assert.AreEqual(CaretMotion.LineStart, EditorKeyMap.Motion(Pressed(Key.Left, KeyModifiers.Meta | KeyModifiers.Shift), keys, out extend));
                Assert.IsTrue(extend);
                Assert.AreEqual(CaretMotion.DocumentStart, EditorKeyMap.Motion(Pressed(Key.Up, KeyModifiers.Meta), keys, out extend));
                Assert.AreEqual(CaretMotion.DocumentEnd, EditorKeyMap.Motion(Pressed(Key.Down, KeyModifiers.Meta | KeyModifiers.Shift), keys, out extend));
                Assert.IsTrue(extend);
                Assert.AreEqual(CaretMotion.Left, EditorKeyMap.Motion(Pressed(Key.Left, KeyModifiers.None), keys, out extend));
                Assert.IsNull(EditorKeyMap.Motion(Pressed(Key.Right, KeyModifiers.Control), keys, out extend), "Control+arrow is not a Mac text gesture");
                Assert.IsNull(EditorKeyMap.Motion(Pressed(Key.A, KeyModifiers.None), keys, out extend));
            }
            finally
            {
                keys.CommandModifiers = command;
                keys.WholeWordTextActionModifiers = word;
                keys.MoveCursorToTheStartOfLine.Remove(lineStart);
                keys.MoveCursorToTheStartOfLineWithSelection.Remove(lineStartSelecting);
            }
        });

        static KeyEventArgs Pressed(Key key, KeyModifiers modifiers) => new() { Key = key, KeyModifiers = modifiers };
    }

    [TestMethod]
    public void SelectionMadeInTheView_IsAdoptedAsTheOneSelection()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("hello world");
            var area = editor.Editor.TextArea;

            // What AvaloniaEdit's pointer handling does for a click and a drag: move its caret, then set its selection.
            area.Caret.Offset = 4;
            Assert.AreEqual(TextSelection.At(4), editor.Session.Selection);

            area.Caret.Offset = 9;
            area.Selection = Selection.Create(area, 4, 9);
            Assert.AreEqual(new TextSelection(Anchor: 4, Caret: 9), editor.Session.Selection);

            // A backward drag: the caret is the start of the selected text.
            area.Caret.Offset = 2;
            area.Selection = Selection.Create(area, 9, 2);
            Assert.AreEqual(new TextSelection(Anchor: 9, Caret: 2), editor.Session.Selection);

            editor.Type("X");
            Assert.AreEqual("heXld", editor.CoreText, "typing replaced the selection that was made in the view");
            Assert.AreEqual(TextSelection.At(3), editor.Session.Selection);
            editor.Close();
        });
    }

    [TestMethod]
    public void Select_PositionsInsideACharacterOrOutsideTheText_MoveToValidPositions()
    {
        UiSession.Run(() =>
        {
            // Offsets: a=0, pair=1..2, CR=3, LF=4, b=5.
            var editor = new EditorHarness("a" + Grinning + "\r\nb");
            var area = editor.Editor.TextArea;

            editor.Session.Select(new TextSelection(Anchor: 2, Caret: 4));
            Assert.AreEqual(new TextSelection(Anchor: 1, Caret: 3), editor.Session.Selection);
            Assert.AreEqual(3, area.Caret.Offset);

            editor.Session.Select(TextSelection.At(99));
            Assert.AreEqual(TextSelection.At(6), editor.Session.Selection);

            // The view cannot keep its caret inside the pair either.
            area.Caret.Offset = 2;
            Assert.AreEqual(TextSelection.At(1), editor.Session.Selection);
            Assert.AreEqual(1, area.Caret.Offset);
            editor.Close();
        });
    }

    [TestMethod]
    public void ForeignEditThatLeavesTheCaretInsideCrLf_MovesItToAValidPosition()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("a\nb");
            editor.Session.Select(TextSelection.At(1));

            // Another client turns the LF into CR LF by inserting a CR exactly at the caret.
            editor.Document.ApplyEdits(editor.Document.Version, [TextEdit.Insert(1, "\r")]);
            UiSession.Pump();

            Assert.AreEqual("a\r\nb", editor.ViewText);
            Assert.AreEqual(TextSelection.At(1), editor.Session.Selection);
            Assert.AreEqual(1, editor.Editor.TextArea.Caret.Offset);
            editor.Close();
        });
    }

    [TestMethod]
    public void RectangularAndMultipleSelections_CannotBeCreated()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("abc\ndef\nghi");
            var area = editor.Editor.TextArea;
            editor.Session.Select(TextSelection.At(1));

            // AvaloniaEdit's box-selection commands and their Alt+Shift+arrow gestures.
            RectangleSelection.BoxSelectDownByLine.Execute(null, area);
            RectangleSelection.BoxSelectRightByCharacter.Execute(null, area);
            editor.Press(Key.Down, RawInputModifiers.Alt | RawInputModifiers.Shift);
            editor.Press(Key.Right, RawInputModifiers.Alt | RawInputModifiers.Shift);
            UiSession.Pump();

            Assert.IsFalse(area.Options.EnableRectangularSelection);
            Assert.IsNotInstanceOfType(area.Selection, typeof(RectangleSelection));
            Assert.IsLessThanOrEqualTo(1, area.Selection.Segments.Count(), "the view holds at most one selected range");
            Assert.AreEqual(TextSelection.At(1), editor.Session.Selection);

            // Extending still yields one contiguous range across lines, not a box.
            editor.Press(Key.Down, RawInputModifiers.Shift);
            Assert.AreEqual(new TextSelection(Anchor: 1, Caret: 5), editor.Session.Selection);
            Assert.AreEqual(1, area.Selection.Segments.Count());
            Assert.AreEqual("bc\nd", area.Selection.GetText());
            editor.Close();
        });
    }
}
