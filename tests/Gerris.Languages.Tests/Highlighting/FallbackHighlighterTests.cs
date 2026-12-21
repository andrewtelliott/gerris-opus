using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;
using Gerris.Platform.Native;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Highlighting;

/// <summary>
/// G-110: every language gets the best coloring engine that works (Tree-sitter, else TextMate, else plain), and a
/// missing grammar is a reported fallback, never an exception.
/// </summary>
[TestClass]
public sealed class FallbackHighlighterTests
{
    private static readonly LanguageRegistry Shipped = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);

    [TestMethod]
    public void Select_EveryShippedLanguage_UsesItsTreeSitterGrammarOrTheTextMateFallback()
    {
        var store = new GrammarStore();
        var highlighter = new FallbackHighlighter(store);
        var textMate = new List<string>();

        foreach (var language in Shipped.Languages)
        {
            var selection = highlighter.Select(Shipped, language.Id);

            Assert.AreEqual(language.Id, selection.LanguageId);
            Assert.IsNull(selection.Reason, $"{language.Id}: {selection.Reason}");
            if (language.Grammar is not null)
            {
                Assert.AreEqual(HighlightEngine.TreeSitter, selection.Engine, language.Id);
            }
            else if (selection.Engine == HighlightEngine.TextMate)
            {
                textMate.Add(language.Id);
            }
            else
            {
                Assert.Contains(language.Id, NoBundledGrammar, "Only languages without a bundled grammar may be left uncolored.");
                Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
            }
        }

        textMate.Sort(StringComparer.Ordinal);
        CollectionAssert.AreEqual(
            new[] { "dockerfile", "dotenv", "gitignore", "ini", "less", "makefile", "markdown", "msbuild", "powershell", "scss", "slnx", "solution", "sql", "toml", "xml", "xslt", "yaml" },
            textMate);
        Assert.IsEmpty(store.Loaded, "Selecting an engine must not keep any Tree-sitter grammar loaded.");
    }

    /// <summary>Shipped languages with neither a Tree-sitter grammar nor a TextMate grammar in TextMateSharp.Grammars 2.0.3.</summary>
    private static readonly string[] NoBundledGrammar = ["plaintext", "sass", "vue"];

    [TestMethod]
    public void TokenizeLine_LanguageWithoutTreeSitterGrammar_YieldsKeywordStringAndCommentSpans()
    {
        // The default 500 ms line limit is wall-clock: a loaded machine cuts a line short and colours nothing. This test
        // asserts colours, not timing, so it gets a limit no load reaches.
        var highlighter = new FallbackHighlighter(new GrammarStore(), TimeSpan.FromSeconds(30));
        var selection = highlighter.Select(Shipped.Detect("build/Dockerfile"));
        Assert.AreEqual(HighlightEngine.TextMate, selection.Engine, $"{selection.Reason}");
        FallbackLineState? state = null;

        const string comment = "# build image";
        CollectionAssert.AreEqual(
            new[] { new HighlightSpan(0, comment.Length, HighlightCategory.Comment) },
            Tokenize(highlighter, selection, comment, ref state));

        const string from = "FROM alpine:3.20 AS build";
        CollectionAssert.AreEqual(
            new[]
            {
                Span(from, "FROM", HighlightCategory.Keyword),
                new HighlightSpan(from.IndexOf(" AS ", StringComparison.Ordinal) + 1, 2, HighlightCategory.Keyword),
            },
            Tokenize(highlighter, selection, from, ref state));

        const string run = "RUN echo \"hello world\"";
        CollectionAssert.AreEqual(
            new[] { Span(run, "RUN", HighlightCategory.Keyword), Span(run, "\"hello world\"", HighlightCategory.String) },
            Tokenize(highlighter, selection, run, ref state));
    }

    [TestMethod]
    public void TokenizeLine_ConstructOpenAtLineEnd_ContinuesThroughEmptyLinesWithTheReturnedState()
    {
        var highlighter = new FallbackHighlighter(new GrammarStore());
        var selection = highlighter.Select(Shipped, "dockerfile");
        const string opening = "LABEL note=\"first";
        const string closing = "second\" rest";

        FallbackLineState? state = null;
        var first = Tokenize(highlighter, selection, opening, ref state);
        var inString = state;
        var blank = Tokenize(highlighter, selection, string.Empty, ref state);
        var last = Tokenize(highlighter, selection, closing, ref state);

        CollectionAssert.AreEqual(
            new[] { Span(opening, "LABEL", HighlightCategory.Keyword), Span(opening, "\"first", HighlightCategory.String) },
            first);
        Assert.IsNotNull(inString);
        Assert.IsEmpty(blank);
        CollectionAssert.AreEqual(new[] { Span(closing, "second\"", HighlightCategory.String) }, last);

        // The same line as the first line of a document: the quote opens a string instead of closing one.
        FallbackLineState? fresh = null;
        CollectionAssert.AreEqual(
            new[] { Span(closing, "\" rest", HighlightCategory.String) },
            Tokenize(highlighter, selection, closing, ref fresh));
    }

    [TestMethod]
    public void TokenizeLine_EmptyOrOverlongLine_YieldsNoSpansAndNeverThrows()
    {
        var highlighter = new FallbackHighlighter(new GrammarStore());
        var textMate = highlighter.Select(Shipped, "dockerfile");
        var plain = highlighter.Select(LanguageRegistry.PlainText);
        var treeSitter = highlighter.Select(Shipped, "json");

        FallbackLineState? state = null;
        Assert.IsEmpty(Tokenize(highlighter, textMate, string.Empty, ref state));
        Assert.IsNotNull(state, "A TextMate line always ends in a state for the next line.");

        var before = state;
        Assert.IsEmpty(Tokenize(highlighter, textMate, new string('#', FallbackHighlighter.MaxLineLength + 1), ref state));
        Assert.AreSame(before, state, "A skipped line must not change the state.");
        Assert.HasCount(1, Tokenize(highlighter, textMate, new string('#', FallbackHighlighter.MaxLineLength), ref state));

        FallbackLineState? none = null;
        Assert.AreEqual(HighlightEngine.Plain, plain.Engine);
        Assert.IsEmpty(Tokenize(highlighter, plain, "FROM alpine", ref none));
        Assert.IsEmpty(Tokenize(highlighter, plain, string.Empty, ref none));
        Assert.AreEqual(HighlightEngine.TreeSitter, treeSitter.Engine);
        Assert.IsEmpty(Tokenize(highlighter, treeSitter, "{ \"a\": 1 }", ref none));
        Assert.IsNull(none);
    }

    [TestMethod]
    public void Select_ShippedGrammarMissingFromTheBuildOutput_FallsBackToTextMateWithTheReason()
    {
        // A grammar the build filtered out is simply not next to the application: an empty probe directory.
        using var directory = TempWorkspace.Create();
        var highlighter = new FallbackHighlighter(new GrammarStore(new NativeLibraryLocator([directory.Root])));

        var selection = highlighter.Select(Shipped, "csharp");

        Assert.AreEqual(HighlightEngine.TextMate, selection.Engine);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, selection.Reason!.Code);
        Assert.AreEqual(GrammarStore.GrammarUnavailable, selection.Reason.Details!["reason"]);
        Assert.AreEqual("c-sharp", selection.Reason.Details["grammar"]);

        const string line = "// note";
        FallbackLineState? state = null;
        CollectionAssert.AreEqual(
            new[] { new HighlightSpan(0, line.Length, HighlightCategory.Comment) },
            Tokenize(highlighter, selection, line, ref state));
    }

    [TestMethod]
    [DataRow("verilog", ErrorCodes.ProviderUnavailable, DisplayName = "grammar shipped by the package, filtered out of the build")]
    [DataRow("no-such-grammar", ErrorCodes.ProviderUnavailable, DisplayName = "unknown grammar")]
    [DataRow("../tree-sitter-json", ErrorCodes.InvalidArgument, DisplayName = "not a grammar id")]
    public void Select_UnavailableGrammarAndNoTextMateGrammar_IsPlainWithTheReason(string grammar, string code)
    {
        var store = new GrammarStore();
        var highlighter = new FallbackHighlighter(store);

        var selection = highlighter.Select(new LanguageDefinition("verilog", Grammar: grammar));

        Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
        Assert.AreEqual(code, selection.Reason!.Code);
        Assert.Contains(grammar, selection.Reason.Message);
        Assert.IsEmpty(store.Loaded);

        FallbackLineState? state = null;
        Assert.IsEmpty(Tokenize(highlighter, selection, "module top;", ref state));
        Assert.IsNull(state);
    }

    [TestMethod]
    public void Select_UnknownLanguageId_IsPlainWithNotFound()
    {
        var highlighter = new FallbackHighlighter(new GrammarStore());

        var selection = highlighter.Select(Shipped, "klingon");

        Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
        Assert.AreEqual("klingon", selection.LanguageId);
        Assert.AreEqual(ErrorCodes.NotFound, selection.Reason!.Code);
        Assert.AreEqual(FallbackHighlighter.UnknownLanguage, selection.Reason.Details!["reason"]);
    }

    [TestMethod]
    public void TokenizeLine_FromManyThreads_GivesEveryCallerTheSameSpans()
    {
        var highlighter = new FallbackHighlighter(new GrammarStore());
        const string run = "RUN echo \"hello world\"";
        const string comment = "# done";
        var expectedRun = new[] { Span(run, "RUN", HighlightCategory.Keyword), Span(run, "\"hello world\"", HighlightCategory.String) };
        var expectedComment = new[] { new HighlightSpan(0, comment.Length, HighlightCategory.Comment) };

        Parallel.For(0, 64, _ =>
        {
            var selection = highlighter.Select(Shipped, "dockerfile");
            FallbackLineState? state = null;
            for (var i = 0; i < 20; i++)
            {
                state = TokenizeOrCutShort(highlighter, selection, run, state, expectedRun);
                state = TokenizeOrCutShort(highlighter, selection, comment, state, expectedComment);
            }
        });
    }

    [TestMethod]
    [DataRow("source.x keyword.control.x", HighlightCategory.Keyword)]
    [DataRow("source.x keyword.operator.assignment.x", HighlightCategory.Operator)]
    [DataRow("source.x keyword.operator.new.x", HighlightCategory.Keyword)]
    [DataRow("source.x string.quoted.double.x punctuation.definition.string.begin.x", HighlightCategory.String)]
    [DataRow("source.x string.quoted.double.x constant.character.escape.x", HighlightCategory.Escape)]
    [DataRow("source.x string.quoted.double.x unknown.scope.x", HighlightCategory.String)]
    [DataRow("source.x string.template.x meta.embedded.line.x", HighlightCategory.Plain)]
    [DataRow("source.x string.template.x meta.embedded.line.x constant.numeric.decimal.x", HighlightCategory.Number)]
    [DataRow("source.x comment.line.x punctuation.definition.comment.x", HighlightCategory.Comment)]
    [DataRow("source.x constant.language.boolean.x", HighlightCategory.Constant)]
    [DataRow("source.x meta.tag.x punctuation.definition.tag.begin.x", HighlightCategory.Punctuation)]
    [DataRow("text.xml meta.tag.xml entity.name.tag.localname.xml", HighlightCategory.Tag)]
    [DataRow("text.xml meta.tag.xml entity.other.attribute-name.localname.xml", HighlightCategory.Attribute)]
    [DataRow("source.css support.type.property-name.css", HighlightCategory.Property)]
    [DataRow("source.x support.type.primitive.x", HighlightCategory.Type)]
    [DataRow("text.html.markdown markup.heading.markdown punctuation.definition.heading.markdown", HighlightCategory.Heading)]
    [DataRow("source.x meta.block.x", HighlightCategory.Plain)]
    [DataRow("source.x stringly.typed.x", HighlightCategory.Plain)]
    public void Categorize_ScopeStack_InnermostScopeWithARuleWinsByLongestPrefix(string scopes, HighlightCategory expected)
    {
        Assert.AreEqual(expected, TextMateScopes.Categorize([.. scopes.Split(' ')]));
    }

    private static List<HighlightSpan> Tokenize(FallbackHighlighter highlighter, HighlightSelection selection, string line, ref FallbackLineState? state)
    {
        var spans = new List<HighlightSpan>();
        state = highlighter.TokenizeLine(selection, line.AsMemory(), state, spans, out var complete);
        Assert.IsTrue(complete, $"'{line}' ran out of its time limit.");
        return spans;
    }

    // Under heavy load a line may run out of time. Then it must say so (no spans, no state); a complete line must match.
    private static FallbackLineState? TokenizeOrCutShort(FallbackHighlighter highlighter, HighlightSelection selection, string line, FallbackLineState? state, HighlightSpan[] expected)
    {
        var spans = new List<HighlightSpan>();
        var next = highlighter.TokenizeLine(selection, line.AsMemory(), state, spans, out var complete);
        if (complete)
        {
            CollectionAssert.AreEqual(expected, spans);
            return next;
        }

        Assert.IsEmpty(spans);
        Assert.IsNull(next);
        return null;
    }

    private static HighlightSpan Span(string line, string text, HighlightCategory category) =>
        new(line.IndexOf(text, StringComparison.Ordinal), text.Length, category);
}
