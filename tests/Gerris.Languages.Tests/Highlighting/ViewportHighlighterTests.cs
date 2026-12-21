using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Tests.Highlighting;

[TestClass]
public sealed class ViewportHighlighterTests
{
    private const string Line = "var x = 1;\n";
    private const int Lines = 300;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Highlight_Viewport_QueriesOnlyVisibleLinesPlusMargin()
    {
        var text = Document(Lines);
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        var viewport = Viewport(150, 160);
        using var tree = await ParseAsync(store, text);
        var viewer = new ViewportHighlighter(highlighter);

        var result = viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, viewport).Value;

        Assert.AreEqual(TextRange.FromBounds(Offset(148), Offset(163) - 1), result.Queried);
        Assert.AreEqual(1, viewer.QueryCount);
        Assert.IsTrue(result.Spans.All(s => viewport.Start <= s.Start && s.Start + s.Length <= viewport.End), "Spans must be clipped to the viewport.");
    }

    [TestMethod]
    public async Task Highlight_ScrollWithinCachedMargin_ReusesResultWithoutQuerying()
    {
        var text = Document(Lines);
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, text);
        var viewer = new ViewportHighlighter(highlighter);
        viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, Viewport(150, 160));

        var scrolled = viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, Viewport(151, 161)).Value;

        Assert.AreEqual(1, viewer.QueryCount);
        Assert.AreEqual(TextRange.FromBounds(Offset(148), Offset(163) - 1), scrolled.Queried);
    }

    [TestMethod]
    public async Task Highlight_EditedViewport_RequeriesOnlyTheViewportForTheNewVersion()
    {
        var before = Document(Lines);
        var after = before.Remove(Offset(155) + 8, 1).Insert(Offset(155) + 8, "2");
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var treeBefore = await ParseAsync(store, before);
        using var treeAfter = await ParseAsync(store, after);
        var viewer = new ViewportHighlighter(highlighter);
        var viewport = Viewport(150, 160);
        viewer.Highlight(viewer.Begin(), treeBefore, DocumentVersion.Initial, viewport);

        var updated = viewer.Highlight(viewer.Begin(), treeAfter, DocumentVersion.Initial.Next(), viewport).Value;

        Assert.AreEqual(2, viewer.QueryCount);
        Assert.AreEqual(TextRange.FromBounds(Offset(148), Offset(163) - 1), updated.Queried);
    }

    [TestMethod]
    public async Task Highlight_SameViewportAfterEdit_DoesNotReturnSpansFromTheOldVersion()
    {
        var before = Document(Lines);
        var after = before.Remove(Offset(155), 3).Insert(Offset(155), "int");
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var treeBefore = await ParseAsync(store, before);
        using var treeAfter = await ParseAsync(store, after);
        var viewer = new ViewportHighlighter(highlighter);
        var viewport = Viewport(150, 160);
        viewer.Highlight(viewer.Begin(), treeBefore, DocumentVersion.Initial, viewport);

        var updated = viewer.Highlight(viewer.Begin(), treeAfter, DocumentVersion.Initial.Next(), viewport).Value;

        var lineStart = Offset(155);
        Assert.IsTrue(updated.Spans.Any(s => s.Start == lineStart && s.Length == 3 && s.Category == HighlightCategory.Type),
            "The edited predefined type must be highlighted from the new text.");
    }

    [TestMethod]
    public async Task Highlight_StaleRequest_FailsWithoutQueryingOrCaching()
    {
        var text = Document(Lines);
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, text);
        var viewer = new ViewportHighlighter(highlighter);
        var stale = viewer.Begin();
        var current = viewer.Begin();

        var rejected = viewer.Highlight(stale, tree, DocumentVersion.Initial, Viewport(150, 160));
        var accepted = viewer.Highlight(current, tree, DocumentVersion.Initial, Viewport(150, 160));

        Assert.IsFalse(rejected.IsSuccess);
        Assert.AreEqual(ErrorCodes.StaleVersion, rejected.Error!.Code);
        Assert.IsTrue(accepted.IsSuccess);
        Assert.AreEqual(1, viewer.QueryCount);
    }

    [TestMethod]
    public async Task Highlight_ViewportOutsideText_ReturnsInvalidArgument()
    {
        var text = Document(3);
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, text);
        var viewer = new ViewportHighlighter(highlighter);

        var result = viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, TextRange.FromBounds(0, text.Length + 1));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual(0, viewer.QueryCount);
    }

    [TestMethod]
    public async Task Highlight_MinifiedMegabyteLine_QueriesBoundedWindowAroundEachViewport()
    {
        var text = string.Concat(Enumerable.Repeat("var x=1;", 125_000));
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, text);
        var viewer = new ViewportHighlighter(highlighter);
        var middle = TextRange.FromStartLength(500_000, 40);

        var first = viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, TextRange.FromStartLength(0, 40)).Value;
        var second = viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, middle);

        Assert.IsTrue(first.Queried.Length <= ViewportHighlighter.MaxViewportChars, "The range must be capped in characters.");
        Assert.IsTrue(second.IsSuccess, "A viewport inside a minified line must not exceed the capture limit.");
        Assert.IsTrue(second.Value.Queried.Start <= middle.Start && middle.End <= second.Value.Queried.End, "The window must contain the viewport.");
        Assert.IsTrue(second.Value.Queried.Length <= ViewportHighlighter.MaxViewportChars, "The range must be capped in characters.");
        Assert.IsTrue(second.Value.Spans.Count > 0, "Visible tokens must be highlighted.");
        Assert.AreEqual(2 * (ViewportHighlighter.MaxViewportChars / ViewportHighlighter.MaxWindowChars), viewer.QueryCount);
    }

    [TestMethod]
    public async Task Highlight_ThreeHundredWideLines_ColoursLastLineAndReusesCache()
    {
        var text = string.Concat(Enumerable.Repeat(WideLine, 300));
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, text);
        var viewer = new ViewportHighlighter(highlighter);
        var viewport = TextRange.FromStartLength(0, text.Length);
        var lastLine = text.Length - WideLine.Length;

        var first = viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, viewport).Value;
        viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, viewport);

        Assert.IsTrue(first.Spans.Any(s => s.Category == HighlightCategory.Keyword && s.Start >= lastLine), "The last line must be coloured.");
        Assert.AreEqual(1, viewer.QueryCount);
    }

    [TestMethod]
    public async Task Highlight_ViewportLargerThanWindow_SplitsIntoWindowsAndColoursLastLine()
    {
        var text = string.Concat(Enumerable.Repeat(WideLine, 1000));
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, text);
        var viewer = new ViewportHighlighter(highlighter);
        var lastLine = text.Length - WideLine.Length;

        var result = viewer.Highlight(viewer.Begin(), tree, DocumentVersion.Initial, TextRange.FromStartLength(0, text.Length)).Value;

        Assert.AreEqual(2, viewer.QueryCount);
        Assert.AreEqual(text.Length, result.Queried.Length);
        Assert.IsTrue(result.Spans.Any(s => s.Category == HighlightCategory.Keyword && s.Start >= lastLine), "The last window must be coloured.");
    }

    private const string WideLine = "    var item = Compute(alpha, beta, gamma, delta, epsilon, zeta, eta, theta, iota, kappa, lambda);\n";

    private static string Document(int lines) => string.Concat(Enumerable.Repeat(Line, lines));

    private static int Offset(int line) => line * Line.Length;

    private static TextRange Viewport(int first, int last) => TextRange.FromBounds(Offset(first), Offset(last + 1) - 1);

    private static async Task<SyntaxTree> ParseAsync(GrammarStore store, string text)
    {
        var parsed = await new SyntaxParser(store).ParseAsync("c-sharp", TextBuffer.FromText(text).Snapshot, CancellationToken.None);
        return parsed.Value;
    }
}
