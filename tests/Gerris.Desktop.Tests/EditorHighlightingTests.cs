using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Desktop.Appearance;
using Gerris.Desktop.Editing;
using Gerris.Desktop.Shell;
using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Providers;
using Gerris.Languages.Syntax;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>G-086, G-106, G-107, G-108, G-110: an open document is colored by its language and its highlights follow edits.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class EditorHighlightingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static readonly Lazy<GrammarStore> Grammars = new(() => new GrammarStore());

    private static readonly Lazy<LanguageRegistry> Languages = new(() => LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory));

    [TestMethod]
    public void CSharpVisibleLines_KeywordStringAndCommentArePainted()
    {
        UiSession.RunAsync(async () =>
        {
            var syntax = new FakeSyntax();
            var editor = Open("class C { string s = \"x\"; } // note", syntax);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, syntax, "csharp", () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Keyword));

            var spans = highlights.SpansOf(0);
            Assert.IsTrue(spans.Any(s => s.Category == HighlightCategory.String), "the string literal must be a String span");
            Assert.IsTrue(spans.Any(s => s.Category == HighlightCategory.Comment), "the // comment must be a Comment span");
            UiSession.Pump();
            Assert.IsTrue(ShowsBrush(editor.Editor, editor.Editor.Colorizer.Palette.BrushOf(HighlightCategory.Keyword)));
            editor.Close();
        });
    }

    [TestMethod]
    public void SetLanguage_TrustedWorkspaceGrammar_KeywordIsPainted()
    {
        UiSession.RunAsync(async () =>
        {
            using var workspace = TempWorkspace.Create();
            var language = WorkspaceDemoLanguage(workspace);
            var root = WorkspaceRoot.Open(workspace.Root).Value;
            var syntax = new FakeSyntax();
            var editor = Open("let name = \"gerris\"", syntax, () => new ProviderWorkspace(root, true));
            var highlights = editor.Editor.Highlights!;
            await WaitForAfter(highlights, () => editor.Editor.Session!.Language = language, () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Keyword));
            editor.Close();
        });
    }

    [TestMethod]
    public void SetLanguage_UntrustedWorkspaceGrammar_StaysPlain()
    {
        UiSession.RunAsync(async () =>
        {
            using var workspace = TempWorkspace.Create();
            var language = WorkspaceDemoLanguage(workspace);
            var root = WorkspaceRoot.Open(workspace.Root).Value;
            var editor = Open("let name = \"gerris\"", new FakeSyntax());
            var highlights = editor.Editor.Highlights!;
            await highlights.SetLanguageAsync(language, new ProviderWorkspace(root, false));
            Assert.AreEqual(HighlightEngine.Plain, highlights.Engine);
            Assert.AreEqual(0, highlights.SpansOf(0).Count);
            editor.Close();
        });
    }

    [TestMethod]
    public void RefreshHighlighting_WorkspaceTrustedAfterOpen_KeywordIsPainted()
    {
        UiSession.RunAsync(async () =>
        {
            using var workspace = TempWorkspace.Create();
            var language = WorkspaceDemoLanguage(workspace);
            var root = WorkspaceRoot.Open(workspace.Root).Value;
            var trusted = false;
            var syntax = new FakeSyntax();
            var editor = Open("let name = \"gerris\"", syntax, () => new ProviderWorkspace(root, trusted));
            var highlights = editor.Editor.Highlights!;
            editor.Editor.Session!.Language = language;
            UiSession.Pump();
            trusted = true;
            await WaitForAfter(highlights, editor.Editor.RefreshHighlighting, () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Keyword));
            editor.Close();
        });
    }

    [TestMethod]
    public void TypingBlockCommentOpenerAtStart_ColoursLinesUpToCloserAsComment()
    {
        UiSession.RunAsync(async () =>
        {
            // The grammar opens a comment only with a closing */: an unterminated /* is not a comment (known limit).
            var syntax = new FakeSyntax();
            var editor = Open("int x;\nint y;\n*/\nint z;\n", syntax);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, syntax, "csharp", () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Type));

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
            var syntax = new FakeSyntax();
            var editor = Open("<p>hi</p>\n<script>let x = 1;</script>", syntax);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, syntax, "html", () => highlights.SpansOf(1).Any(s => s.Category == HighlightCategory.Keyword));

            Assert.IsTrue(highlights.SpansOf(1).Any(s => s.Category == HighlightCategory.Keyword), "the script's let must be a Keyword span");
            editor.Close();
        });
    }

    [TestMethod]
    public void RazorCodeBlock_ItsCSharpIsColoredInsideTheBlock()
    {
        UiSession.RunAsync(async () =>
        {
            var syntax = new FakeSyntax();
            var editor = Open("<p>hi</p>\n@code {\n    int count = 0;\n}\n", syntax);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, syntax, "razor", () => highlights.SpansOf(2).Any(s => s.Category == HighlightCategory.Type));

            Assert.IsTrue(
                highlights.SpansOf(2).Any(s => s.Category == HighlightCategory.Type && s.Start == 4 && s.Length == 3),
                "the C# int inside the @code block must be a Type span at its column");
            editor.Close();
        });
    }

    [TestMethod]
    public void TomlDocument_IsColoredByTheTextMateFallback()
    {
        UiSession.RunAsync(async () =>
        {
            var syntax = new FakeSyntax();
            var editor = Open("name = \"gerris\"\n", syntax);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, syntax, "toml", () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.String));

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
            var editor = Open("let x = 1", new FakeSyntax());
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
            var syntax = new FakeSyntax { Grammar = "c-sharp" };
            var editor = Open("class C { }", syntax);
            editor.Editor.Session!.Language = Languages.Value.Find("csharp");
            editor.Editor.CloseDocument();
            UiSession.Pump();

            Assert.IsNull(editor.Editor.Highlights);
            await Task.CompletedTask;
            editor.Close();
        });
    }

    [TestMethod]
    public void StaleResult_AfterNewerSpans_IsNotPublished()
    {
        UiSession.RunAsync(async () =>
        {
            var syntax = new FakeSyntax();
            var editor = Open("x;", syntax);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, syntax, "csharp", () => highlights.Engine == HighlightEngine.TreeSitter);
            var (staleVersion, staleSnapshot) = editor.Document.Current;

            await WaitForAfter(highlights, () =>
            {
                editor.Press(Key.Home, RawInputModifiers.Control);
                editor.Type("int ");
            }, () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Type));
            var published = highlights.SpansOf(0).ToArray();

            // The version is older than the newest one the highlighter has seen: the update must not replace the spans.
            await highlights.UpdateAsync(staleVersion, staleSnapshot, null, TextRange.FromBounds(0, staleSnapshot.Length));

            Assert.IsTrue(published.Length > 0);
            CollectionAssert.AreEqual(published, highlights.SpansOf(0).ToArray(), "a stale update must not replace newer spans");
            editor.Close();
        });
    }

    [TestMethod]
    public void ThemeChange_OnRealEditor_RequestsNothingNew()
    {
        UiSession.RunAsync(async () =>
        {
            var syntax = new FakeSyntax();
            var editor = Open("int x;\nint y;\n", syntax);
            var highlights = editor.Editor.Highlights!;
            await SetLanguageAndWaitFor(editor, syntax, "csharp", () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Type));
            var requests = syntax.Requests;
            var changes = 0;
            highlights.Changed += () => changes++;

            editor.Editor.Apply(new EditorAppearance(EditorAppearance.BuiltInFontFamily, 14, SyntaxPalette.Create(isDark: true), Colors.Black));
            UiSession.Pump();

            Assert.AreEqual(requests, syntax.Requests, "a palette change must not ask the engine for a tree");
            Assert.AreEqual(0, changes, "a palette change must not republish spans");
            editor.Close();
        });
    }

    [TestMethod]
    public void OpenCSharpFile_ThroughTabs_ShowsKeywordBrushOnScreen()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.cs", "class C { string s = \"x\"; }");
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            engine.Workspaces.Open(temp.Root, watch: false);
            shell.Tabs.Open("a.cs");
            var highlights = shell.Editor.Highlights!;

            await WaitForAfter(highlights, () => { }, () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Keyword));
            UiSession.Pump();
            Assert.IsTrue(ShowsBrush(shell.Editor, shell.Editor.Colorizer.Palette.BrushOf(HighlightCategory.Keyword)));
        });
    }

    /// <summary>
    /// Diagnostic for the typing budget, not a pass/fail gate: prints the UI-thread medians per keystroke on a 5,000-line
    /// C# file through the shell, with highlighting on and off, and the core edit alone. Run it on demand with
    /// <c>--filter "FullyQualifiedName~TypingBreakdown"</c>.
    /// </summary>
    [TestMethod]
    [TestCategory("Diagnostic")]
    public void TypingBreakdown_PrintsMedianUiCostPerKeystroke()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("big.cs", string.Join("\n", Enumerable.Range(0, 5000).Select(i => $"int v{i} = {i}; // line {i}")));
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            engine.Workspaces.Open(temp.Root, watch: false);
            shell.Tabs.Open("big.cs");
            var editor = shell.Editor;
            var highlights = editor.Highlights!;
            await WaitForAfter(highlights, () => { }, () => highlights.SpansOf(0).Any(s => s.Category == HighlightCategory.Type));
            editor.Session!.Select(new TextSelection(0, 0));
            var lengthBefore = editor.Session.Document.Snapshot.Length;

            var on = MeasureKeystrokes(editor, shell, 60);
            editor.Session.Language = null;
            UiSession.Pump();
            var off = MeasureKeystrokes(editor, shell, 60);
            var core = new double[60];
            for (var i = 0; i < core.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                editor.Session.InsertText("a");
                core[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                UiSession.Pump();
            }

            Assert.AreEqual(lengthBefore + 180, editor.Session.Document.Snapshot.Length, "every measured keystroke must have been applied");
            Console.WriteLine(
                $"5,000-line C#, 60 keystrokes at line 1, median ms | highlighting on: type {Median(on.Type):F2}, replay+folding+highlight dispatch {Median(on.Replay):F2}, layout {Median(on.Layout):F2} | " +
                $"off: type {Median(off.Type):F2}, replay+folding {Median(off.Replay):F2}, layout {Median(off.Layout):F2} | core edit alone {Median(core):F2}");
        });
    }

    /// <summary>Types 'a' at the caret <paramref name="count"/> times, timing the input call, the replay pass and the layout pass.</summary>
    private static (double[] Type, double[] Replay, double[] Layout) MeasureKeystrokes(CodeEditor editor, Window shell, int count)
    {
        var type = new double[count];
        var replay = new double[count];
        var layout = new double[count];
        for (var i = 0; i < count; i++)
        {
            var start = Stopwatch.GetTimestamp();
            editor.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "a" });
            type[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            start = Stopwatch.GetTimestamp();
            UiSession.Pump();
            replay[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            start = Stopwatch.GetTimestamp();
            shell.UpdateLayout();
            layout[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        return (type, replay, layout);
    }

    private static double Median(double[] values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    /// <summary>A test lease: it parses a document's current text in full with the grammar the test sets, as the engine leases a tree.</summary>
    private sealed class FakeSyntax
    {
        private readonly SyntaxParser _parser;

        public FakeSyntax()
        {
            _parser = new SyntaxParser(Grammars.Value);
            Highlighter = new TreeSitterHighlighter(Grammars.Value);
            Fallback = new FallbackHighlighter(Grammars.Value);
        }

        public TreeSitterHighlighter Highlighter { get; }

        public FallbackHighlighter Fallback { get; }

        /// <summary>The tree-sitter grammar id to parse with; set to the language's grammar before the language is set.</summary>
        public string? Grammar { get; set; }

        /// <summary>Leases made so far; only the UI thread asks.</summary>
        public int Requests { get; private set; }

        public EditorHighlighting Highlighting(Func<ProviderWorkspace?>? workspace = null) => new(LeaseAsync, _parser, Highlighter, Fallback, workspace ?? (() => null));

        private async Task<OperationResult<SyntaxLease>> LeaseAsync(Document document, CancellationToken ct)
        {
            Requests++;
            var (version, snapshot) = document.Current;
            using var session = new SyntaxSession(_parser, Grammar!);
            return await session.RequestAsync(version, snapshot, ct);
        }
    }

    private static EditorHarness Open(string text, FakeSyntax syntax, Func<ProviderWorkspace?>? workspace = null) => new(text, highlighting: syntax.Highlighting(workspace));

    /// <summary>A language a workspace ships: a definition and a TextMate grammar that colours <c>let</c> as a keyword.</summary>
    private static LanguageDefinition WorkspaceDemoLanguage(TempWorkspace workspace)
    {
        workspace.WriteText("ws/demo.json", """{ "id": "demo", "name": "Demo", "extensions": [".demo"] }""");
        workspace.WriteText("ws/demo.tmLanguage.json", """{ "scopeName": "source.demo", "patterns": [ { "name": "keyword.control.demo", "match": "\\blet\\b" } ] }""");
        return LanguageRegistry.Load(new DefinitionDirectory(workspace.PathOf("ws"), DefinitionOrigin.Workspace)).Detect("notes.demo");
    }

    /// <summary>Sets the language, with its grammar on the fake lease, and waits until <paramref name="ready"/> holds.</summary>
    private static Task SetLanguageAndWaitFor(EditorHarness editor, FakeSyntax syntax, string languageId, Func<bool> ready)
    {
        var language = Languages.Value.Find(languageId) ?? throw new InvalidOperationException($"no language {languageId}");
        syntax.Grammar = language.Grammar;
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
