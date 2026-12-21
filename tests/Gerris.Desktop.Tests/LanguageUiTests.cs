using System.Text.Json;
using Avalonia.Input;
using Gerris.Core.Text;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Languages;
using Gerris.Languages.Lsp;

namespace Gerris.Desktop.Tests;

/// <summary>
/// G-121/G-122/G-123/G-125: completion, hover, signature help and diagnostics over the editor. Each result is the
/// server's JSON, parsed by <see cref="LanguageFeatures"/> against the open document, as the session delivers it.
/// </summary>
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
            var ui = new LanguageUi(editor.Editor, Requests(complete: (offset, _) => Task.FromResult<CompletionList?>(
                Completion(editor, offset, """{"items":[{"label":"println","detail":"macro","insertText":"println!()"}]}"""))));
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
    public void Completion_EnterAfterAKeystrokeBeforeTheRefetchReturns_AcceptsTheStillMatchingEntry()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("");
            var requests = 0;
            var ui = new LanguageUi(editor.Editor, Requests(complete: (offset, _) =>
            {
                // The refetch after the keystroke stays pending, so Enter arrives while the list is stale.
                requests++;
                return requests == 1
                    ? Task.FromResult<CompletionList?>(Completion(editor, offset, """{"items":[{"label":"println","detail":"macro","insertText":"println!()"}]}"""))
                    : new TaskCompletionSource<CompletionList?>().Task;
            }));
            editor.Type("pr");
            Settle(ui.RequestCompletionAsync(CancellationToken.None));

            editor.Type("i");
            Assert.IsTrue(ui.Completion.IsOpen, "the stale list still filters by the typed prefix");

            editor.Press(Key.Enter);
            Assert.AreEqual("println!()", editor.CoreText, "the entry is accepted from the stale list over the typed word");
            Assert.IsFalse(ui.Completion.IsOpen);
            editor.Close();
        });
    }

    [TestMethod]
    public void Completion_AdditionalTextEdits_AppliesThemInOneUndoStepAndPlacesTheCaretAfterTheEntry()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("");
            editor.Type("fn main() {}");
            editor.Press(Key.Enter);
            editor.Type("pr");
            const string json = """{"items":[{"label":"println","insertText":"println!()","additionalTextEdits":[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}},"newText":"use std::io;\n"}]}]}""";
            var ui = new LanguageUi(editor.Editor, Requests(complete: (offset, _) => Task.FromResult<CompletionList?>(
                Completion(editor, offset, json))));
            var depth = editor.Session.Document.UndoDepth;

            Settle(ui.RequestCompletionAsync(CancellationToken.None));
            Assert.IsTrue(ui.Completion.IsOpen);

            editor.Press(Key.Enter);

            Assert.AreEqual("use std::io;\nfn main() {}\nprintln!()", editor.CoreText, "the import is added above and the word is replaced");
            Assert.AreEqual(editor.CoreText.Length, editor.Session.Selection.Caret, "the caret follows the inserted entry");
            Assert.AreEqual(depth + 1, editor.Session.Document.UndoDepth, "the accept, additional edit included, is one undo step");
            editor.Session.Document.Undo();
            Assert.AreEqual("fn main() {}\npr", editor.CoreText, "one undo restores the text before the accept");
            editor.Close();
        });
    }

    [TestMethod]
    public void Completion_TypingANonWordCharacter_CancelsThePopupAndTheTextGoesOnIntoTheEditor()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness("");
            var ui = new LanguageUi(editor.Editor, Requests(complete: (offset, _) => Task.FromResult<CompletionList?>(
                Completion(editor, offset, """{"items":[{"label":"println","insertText":"println"}]}"""))));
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
            var ui = new LanguageUi(editor.Editor, Requests(complete: (offset, _) => Task.FromResult<CompletionList?>(
                Completion(editor, offset, """{"items":[{"label":"println","insertText":"println","commitCharacters":["("]}]}"""))));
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
            var ui = new LanguageUi(editor.Editor, Requests(hover: (offset, _) => Task.FromResult<HoverInfo?>(
                Hover(editor, """{"contents":"two: a word"}"""))));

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
            var ui = new LanguageUi(editor.Editor, Requests(hover: (_, _) =>
            {
                // The server answered for the current version; the document then changes before the answer is shown.
                var info = Hover(editor, """{"contents":"stale"}""");
                editor.Type("x");
                return Task.FromResult<HoverInfo?>(info);
            }));

            Settle(ui.RequestHoverAsync(5, CancellationToken.None));

            Assert.IsFalse(ui.Hover.IsOpen);
            Assert.AreEqual("", ui.Hover.Text);
            editor.Close();
        });
    }

    [TestMethod]
    [DataRow("""{"signatures":[{"label":"f(a, bc)","parameters":[{"label":[2,3]},{"label":[5,7]}]}],"activeSignature":0,"activeParameter":1}""", "bc")]
    [DataRow("""{"signatures":[{"label":"f(a, bc)","parameters":[{"label":[2,3]},{"label":[5,7]}]}],"activeSignature":0}""", "a")]
    public void Signature_ActiveParameter_EmphasisesOnlyThatSpan(string json, string expected)
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var ui = new LanguageUi(editor.Editor, Requests(signature: (_, _) => Task.FromResult<SignatureInfo?>(
                Signature(editor, json))));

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
            ui.ShowDiagnostics(Diagnostics(editor, Sample));

            ui.Diagnostics.List.SelectedIndex = 0;

            // Line 2 column 2 through column 4 (end exclusive) is "wo".
            Assert.AreEqual(new TextSelection(5, 7), editor.Session.Selection);
            Assert.AreEqual("wo", editor.Session.Mirror.Snapshot.GetText(5, 2));
            editor.Close();
        });
    }

    [TestMethod]
    public void Diagnostics_RangePastTheLineEnd_StaysOnItsLine()
    {
        UiSession.Run(() =>
        {
            var editor = new EditorHarness(Lines);
            var ui = new LanguageUi(editor.Editor, Requests());
            ui.ShowDiagnostics(Diagnostics(editor, """{"uri":"file:///main.rs","diagnostics":[{"range":{"start":{"line":0,"character":40},"end":{"line":0,"character":50}},"severity":1,"message":"stale"}]}"""));

            ui.Diagnostics.List.SelectedIndex = 0;

            Assert.AreEqual(new TextSelection(3, 3), editor.Session.Selection, "the columns clamp to the end of line 1, 'one'");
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
            ui.ShowDiagnostics(Diagnostics(editor, Sample));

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

            ui.ShowDiagnostics(Diagnostics(editor, Sample));

            CollectionAssert.AreEqual(new[] { 1 }, editor.Editor.Markers.Lines(MarkerKind.Error).ToArray());
            CollectionAssert.AreEqual(new[] { 0 }, editor.Editor.Markers.Lines(MarkerKind.Warning).ToArray());
            CollectionAssert.AreEquivalent(new[] { 2, 0 }, editor.Editor.Markers.Lines(MarkerKind.Information).ToArray(), "information and hints share the marker");
            editor.Close();
        });
    }

    /// <summary>The publishDiagnostics params: error on line 2, warning on line 1, information on line 3, hint on line 1.</summary>
    private const string Sample =
        """{"uri":"file:///main.rs","diagnostics":[{"range":{"start":{"line":1,"character":1},"end":{"line":1,"character":3}},"severity":1,"message":"bad"},""" +
        """{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}},"severity":2,"message":"careful"},""" +
        """{"range":{"start":{"line":2,"character":0},"end":{"line":2,"character":1}},"severity":3,"message":"note"},""" +
        """{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}},"severity":4,"message":"hint"}]}""";

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    private static CompletionList Completion(EditorHarness editor, int offset, string json) =>
        LanguageFeatures.ParseCompletion(editor.Session.Document, offset, PositionEncoding.Utf16, Json(json)).Value;

    private static HoverInfo? Hover(EditorHarness editor, string json) =>
        LanguageFeatures.ParseHover(editor.Session.Document, Json(json)).Value;

    private static SignatureInfo? Signature(EditorHarness editor, string json) =>
        LanguageFeatures.ParseSignatureHelp(editor.Session.Document, Json(json)).Value;

    private static IReadOnlyList<DiagnosticEntry> Diagnostics(EditorHarness editor, string json) =>
        LanguageFeatures.ParseDiagnostics(editor.Session.Document, PositionEncoding.Utf16, Json(json)).Value;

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
