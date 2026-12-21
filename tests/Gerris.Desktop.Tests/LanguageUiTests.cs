using Avalonia.Input;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Languages;

namespace Gerris.Desktop.Tests;

/// <summary>G-121/G-122/G-123/G-125: completion, hover, signature help and diagnostics over the editor, fed by in-test results.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class LanguageUiTests
{
    private const string Lines = "one\ntwo\nthree";

    [TestMethod]
    public void Completion_EnterAccepts_InsertsTheSelectedTextInPlaceOfTheWordWithoutALineBreak()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("");
            var ui = new LanguageUi(editor.Editor, Requests(complete: (_, _) => Task.FromResult<CompletionList?>(
                new CompletionList(editor.Session.Document.Version.Value, 0, false, [new CompletionEntry("println", "macro", "println!()", [])]))));
            editor.Type("pr");

            Settle(ui.RequestCompletionAsync(CancellationToken.None));
            Assert.IsTrue(ui.Completion.IsOpen);

            editor.Press(Key.Enter);
            Assert.AreEqual("println!()", editor.CoreText, "the word is replaced by the entry's insert text");
            Assert.IsFalse(ui.Completion.IsOpen);
            editor.Close();
        });
    }

    [TestMethod]
    public void Completion_TypingANonWordCharacter_CancelsThePopupAndTheTextGoesOnIntoTheEditor()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("");
            var ui = new LanguageUi(editor.Editor, Requests(complete: (_, _) => Task.FromResult<CompletionList?>(
                new CompletionList(editor.Session.Document.Version.Value, 0, false, [new CompletionEntry("println", null, "println", [])]))));
            editor.Type("pr");
            Settle(ui.RequestCompletionAsync(CancellationToken.None));
            Assert.IsTrue(ui.Completion.IsOpen);

            editor.Type("!");
            Assert.IsFalse(ui.Completion.IsOpen, "a non-word character makes the list obsolete");
            editor.Press(Key.Enter);
            Assert.AreEqual("pr!\n", editor.CoreText, "Enter is no longer taken by the popup");
            editor.Close();
        });
    }

    [TestMethod]
    public void Completion_CommitCharacter_AcceptsThenTypesTheCharacter()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("");
            var ui = new LanguageUi(editor.Editor, Requests(complete: (_, _) => Task.FromResult<CompletionList?>(
                new CompletionList(editor.Session.Document.Version.Value, 0, false, [new CompletionEntry("println", null, "println", ["("])]))));
            editor.Type("pr");
            Settle(ui.RequestCompletionAsync(CancellationToken.None));
            Assert.IsTrue(ui.Completion.IsOpen, "precondition: the popup is open before the commit character");
            editor.Type("(");
            Assert.AreEqual("println(", editor.CoreText, "the entry is accepted, then the commit character is typed after it");
            Assert.IsFalse(ui.Completion.IsOpen);
            editor.Close();
        });
    }

    [TestMethod]
    public void Hover_ResultAtCurrentVersion_ShowsItsTextAtItsOffsetLine()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var ui = new LanguageUi(editor.Editor, Requests(hover: (_, _) => Task.FromResult<HoverInfo?>(
                new HoverInfo(editor.Session.Document.Version.Value, 5, "two: a word"))));

            Settle(ui.RequestHoverAsync(5, CancellationToken.None));

            Assert.IsTrue(ui.Hover.IsOpen);
            Assert.AreEqual("two: a word", ui.Hover.Text);
            Assert.AreEqual(EditorPlacement.At(editor.Editor, 5).Y, ui.Hover.VerticalOffset, "placed at the hovered line");
            Assert.IsTrue(ui.Hover.VerticalOffset > EditorPlacement.At(editor.Editor, 0).Y, "lower than the first line");
            editor.Close();
        });
    }

    [TestMethod]
    public void Hover_ResultForAnEditedDocument_IsDiscarded()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var version = editor.Session.Document.Version.Value;
            var ui = new LanguageUi(editor.Editor, Requests(hover: (_, _) =>
            {
                // The document changes while the server answers; the answer is for the old version.
                editor.Type("x");
                return Task.FromResult<HoverInfo?>(new HoverInfo(version, 5, "stale"));
            }));

            Settle(ui.RequestHoverAsync(5, CancellationToken.None));

            Assert.IsFalse(ui.Hover.IsOpen);
            Assert.AreEqual("", ui.Hover.Text);
            editor.Close();
        });
    }

    [TestMethod]
    [DataRow(5, 2, "bc")]
    [DataRow(99, 2, "")]
    public void Signature_ActiveSpan_EmphasisesOnlyThatSpanAndClampsOutOfRange(int start, int length, string expected)
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var ui = new LanguageUi(editor.Editor, Requests(signature: (_, _) => Task.FromResult<SignatureInfo?>(
                new SignatureInfo(editor.Session.Document.Version.Value, "f(a, bc)", start, length))));

            Settle(ui.RequestSignatureAsync(CancellationToken.None));

            Assert.IsTrue(ui.Signature.IsOpen);
            Assert.AreEqual("f(a, bc)", ui.Signature.Label);
            Assert.AreEqual(expected, ui.Signature.ActiveText);
            editor.Close();
        });
    }

    [TestMethod]
    public void Diagnostics_SelectingAnEntry_SelectsItsExactRange()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var ui = new LanguageUi(editor.Editor, Requests());
            ui.ShowDiagnostics(Sample());

            ui.Diagnostics.List.SelectedIndex = 0;

            // Line 2 column 2 through column 4 (end exclusive) is "wo".
            Assert.AreEqual(new TextSelection(5, 7), editor.Session.Selection);
            Assert.AreEqual("wo", editor.Session.Mirror.Snapshot.GetText(5, 2));
            editor.Close();
        });
    }

    [TestMethod]
    public void Diagnostics_RangePastTheEnd_ClampsToTheLastLine()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var ui = new LanguageUi(editor.Editor, Requests());
            ui.ShowDiagnostics([new DiagnosticEntry(DiagnosticSeverity.Error, "stale", 9, 1, 9, 5)]);

            ui.Diagnostics.List.SelectedIndex = 0;

            Assert.AreEqual(new TextSelection(8, 12), editor.Session.Selection, "line 9 is the last line, 'three'");
            editor.Close();
        });
    }

    [TestMethod]
    [DataRow(0, 4)]
    [DataRow(1, 3)]
    [DataRow(2, 2)]
    [DataRow(3, 1)]
    public void Diagnostics_SeverityFilter_ListsTheChosenSeverityAndMoreSevere(int filter, int expectedCount)
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var ui = new LanguageUi(editor.Editor, Requests());
            ui.ShowDiagnostics(Sample());

            ui.Diagnostics.Filter.SelectedIndex = filter;

            Assert.AreEqual(expectedCount, ui.Diagnostics.Visible.Count);
            editor.Close();
        });
    }

    [TestMethod]
    public void Diagnostics_Showing_MarksTheGutterByKind()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var ui = new LanguageUi(editor.Editor, Requests());

            ui.ShowDiagnostics(Sample());

            CollectionAssert.AreEqual(new[] { 1 }, editor.Editor.Markers.Lines(MarkerKind.Error).ToArray());
            CollectionAssert.AreEqual(new[] { 0 }, editor.Editor.Markers.Lines(MarkerKind.Warning).ToArray());
            CollectionAssert.AreEquivalent(new[] { 2, 0 }, editor.Editor.Markers.Lines(MarkerKind.Information).ToArray(), "information and hints share the marker");
            editor.Close();
        });
    }

    /// <summary>Errors on line 2, a warning on line 1, information on line 3 and a hint on line 1 (for filters and markers).</summary>
    private static List<DiagnosticEntry> Sample() =>
    [
        new DiagnosticEntry(DiagnosticSeverity.Error, "bad", 2, 2, 2, 4),
        new DiagnosticEntry(DiagnosticSeverity.Warning, "careful", 1, 1, 1, 2),
        new DiagnosticEntry(DiagnosticSeverity.Information, "note", 3, 1, 3, 2),
        new DiagnosticEntry(DiagnosticSeverity.Hint, "hint", 1, 1, 1, 2),
    ];

    private static LanguageUiRequests Requests(
        Func<int, CancellationToken, Task<CompletionList?>>? complete = null,
        Func<int, CancellationToken, Task<HoverInfo?>>? hover = null,
        Func<int, CancellationToken, Task<SignatureInfo?>>? signature = null) =>
        new(
            complete ?? ((_, _) => Task.FromResult<CompletionList?>(null)),
            hover ?? ((_, _) => Task.FromResult<HoverInfo?>(null)),
            signature ?? ((_, _) => Task.FromResult<SignatureInfo?>(null)));

    /// <summary>The requests above complete synchronously; one pump runs the dispatcher jobs they queued.</summary>
    private static void Settle(Task task)
    {
        UiSession.Pump();
        Assert.IsTrue(task.IsCompletedSuccessfully, "the request finished and its result was shown");
    }
}
