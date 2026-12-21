using Avalonia.Input;
using Gerris.Core.Documents;
using Gerris.Core.Text;
using Gerris.Desktop.Appearance;
using Gerris.Desktop.Editing;
using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;

namespace Gerris.Desktop.Tests;

/// <summary>G-086, G-106, G-107, G-108, G-110: an open document is colored by its language and its highlights follow edits.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorHighlightingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static readonly Lazy<EditorHighlighting> Services = new(() =>
    {
        var grammars = new GrammarStore();
        return new EditorHighlighting(new SyntaxParser(grammars), new TreeSitterHighlighter(grammars), new FallbackHighlighter(grammars));
    });

    private static readonly Lazy<LanguageRegistry> Languages = new(() => LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory));

    [TestMethod]
    public void CSharpVisibleLines_KeywordStringAndCommentArePainted()
    {
        UiSession.RunAsync(async () =>
        {
            var editor = new EditorHarness("class C { string s = \"x\"; } // note", highlighting: Services.Value);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, "csharp", () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Keyword));

            var spans = highlights.SpansOf(0);
            Assert.IsTrue(spans.Any(s => s.Category == HighlightCategory.String), "the string literal must be a String span");
            Assert.IsTrue(spans.Any(s => s.Category == HighlightCategory.Comment), "the // comment must be a Comment span");
            UiSession.Pump();
            Assert.IsTrue(ShowsBrush(editor.Editor, editor.Editor.Colorizer.Palette.BrushOf(HighlightCategory.Keyword)));
            editor.Close();
        });
    }

    [TestMethod]
    public void TypingBlockCommentOpenerAtStart_ColoursLinesUpToCloserAsComment()
    {
        UiSession.RunAsync(async () =>
        {
            // The grammar opens a comment only with a closing */: an unterminated /* is not a comment (known limit).
            var editor = new EditorHarness("int x;\nint y;\n*/\nint z;\n", highlighting: Services.Value);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, "csharp", () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Type));

            Assert.IsFalse(highlights.SpansOf(1).Any(s => s.Category == HighlightCategory.Comment));
            editor.Press(Key.Home, RawInputModifiers.Control);
            await WaitForAfter(highlights, () => editor.Type("/*"), () =>
                highlights.SpansOf(1).Any(s => s.Category == HighlightCategory.Comment) &&
                highlights.SpansOf(2).Any(s => s.Category == HighlightCategory.Comment) &&
                !highlights.SpansOf(3).Any(s => s.Category == HighlightCategory.Comment));

            editor.Press(Key.Home, RawInputModifiers.Control);
            editor.Press(Key.Delete);
            editor.Press(Key.Delete);
            await WaitForAfter(highlights, () => { }, () =>
                !highlights.SpansOf(1).Any(s => s.Category == HighlightCategory.Comment) &&
                highlights.SpansOf(1).Any(s => s.Category == HighlightCategory.Type));
            editor.Close();
        });
    }

    [TestMethod]
    public void HtmlScriptElement_ItsCodeIsColoredWithTheJavaScriptGrammar()
    {
        UiSession.RunAsync(async () =>
        {
            var editor = new EditorHarness("<p>hi</p>\n<script>let x = 1;</script>", highlighting: Services.Value);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, "html", () => highlights.SpansOf(1).Any(s => s.Category == HighlightCategory.Keyword));

            Assert.IsTrue(highlights.SpansOf(1).Any(s => s.Category == HighlightCategory.Keyword), "the script's let must be a Keyword span");
            editor.Close();
        });
    }

    [TestMethod]
    public void TomlDocument_IsColoredByTheTextMateFallback()
    {
        UiSession.RunAsync(async () =>
        {
            var editor = new EditorHarness("name = \"gerris\"\n", highlighting: Services.Value);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, "toml", () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.String));

            Assert.AreEqual(HighlightEngine.TextMate, highlights.Engine);
            Assert.IsTrue(highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.String), "the TOML string must be a String span");
            editor.Close();
        });
    }

    [TestMethod]
    public void PlainDocument_HasNoSpans()
    {
        UiSession.RunAsync(() =>
        {
            var editor = new EditorHarness("let x = 1", highlighting: Services.Value);
            UiSession.Pump();

            Assert.AreEqual(HighlightEngine.Plain, editor.Editor.Highlights!.Engine);
            Assert.AreEqual(0, editor.Editor.Highlights!.SpansOf(0).Count);
            editor.Close();
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void CloseDocument_WhileParseRuns_ReleasesHighlighterAndDoesNotThrow()
    {
        UiSession.RunAsync(async () =>
        {
            var editor = new EditorHarness("class C { }", highlighting: Services.Value);
            editor.Editor.Session!.Language = Languages.Value.Find("csharp");
            editor.Editor.CloseDocument();
            UiSession.Pump();

            Assert.IsNull(editor.Editor.Highlights);
            await Task.CompletedTask;
            editor.Close();
        });
    }

    /// <summary>Sets the language and waits until <paramref name="ready"/> holds.</summary>
    private static Task SetLanguageAndWaitFor(EditorHarness editor, string languageId, Func<bool> ready)
    {
        var language = Languages.Value.Find(languageId) ?? throw new InvalidOperationException($"no language {languageId}");
        return WaitForAfter(editor.Editor.Highlights!, () => editor.Editor.Session!.Language = language, ready);
    }

    /// <summary>Runs <paramref name="act"/> on the UI thread, then waits, bounded, until <paramref name="ready"/> holds after a published result.</summary>
    private static async Task WaitForAfter(DocumentHighlighter highlights, Action act, Func<bool> ready)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            if (ready())
            {
                tcs.TrySetResult();
            }
        }

        highlights.Changed += OnChanged;
        try
        {
            act();
            UiSession.Pump();
            if (!ready())
            {
                await tcs.Task.WaitAsync(Wait);
            }
        }
        finally
        {
            highlights.Changed -= OnChanged;
        }

        Assert.IsTrue(ready(), "the highlights must become the expected spans");
    }

    /// <summary>True when a visible text run of <paramref name="editor"/> is painted with exactly <paramref name="brush"/>.</summary>
    private static bool ShowsBrush(CodeEditor editor, Avalonia.Media.IBrush brush) =>
        editor.TextArea.TextView.VisualLines.Any(line =>
            line.Elements.Any(element => ReferenceEquals(element.TextRunProperties.ForegroundBrush, brush)));
}
