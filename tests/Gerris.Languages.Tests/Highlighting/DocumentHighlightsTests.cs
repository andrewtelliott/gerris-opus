using Gerris.Languages.Highlighting;

namespace Gerris.Languages.Tests.Highlighting;

[TestClass]
public sealed class DocumentHighlightsTests
{
    [TestMethod]
    public void SplitByLine_SpanCrossingLineBreak_SplitsIntoPerLineSpans()
    {
        const string text = "/* a\nb */";
        var spans = new[] { new DocumentHighlightSpan(0, text.Length, HighlightCategory.Comment) };

        var pieces = DocumentHighlights.SplitByLine(text, spans);

        CollectionAssert.AreEqual(
            new[] { (0, new HighlightSpan(0, 4, HighlightCategory.Comment)), (1, new HighlightSpan(0, 4, HighlightCategory.Comment)) },
            pieces.ToArray());
    }

    [TestMethod]
    public void SplitByLine_CrlfBreakInsideSpan_ExcludesCarriageReturn()
    {
        const string text = "ab\r\ncd";
        var spans = new[] { new DocumentHighlightSpan(0, text.Length, HighlightCategory.String) };

        var pieces = DocumentHighlights.SplitByLine(text, spans);

        CollectionAssert.AreEqual(
            new[] { (0, new HighlightSpan(0, 2, HighlightCategory.String)), (1, new HighlightSpan(0, 2, HighlightCategory.String)) },
            pieces.ToArray());
    }

    [TestMethod]
    public void SplitByLine_SpanEndingAtLineBreak_DropsEmptyTrailingPiece()
    {
        const string text = "ab\ncd";
        var spans = new[] { new DocumentHighlightSpan(0, 3, HighlightCategory.Keyword) };

        var pieces = DocumentHighlights.SplitByLine(text, spans);

        CollectionAssert.AreEqual(new[] { (0, new HighlightSpan(0, 2, HighlightCategory.Keyword)) }, pieces.ToArray());
    }

    [TestMethod]
    public void SplitByLine_SpanStartingOnLaterLine_ReturnsLineRelativeOffset()
    {
        const string text = "a\nxyz\nq";
        var spans = new[] { new DocumentHighlightSpan(3, 2, HighlightCategory.Number) };

        var pieces = DocumentHighlights.SplitByLine(text, spans);

        CollectionAssert.AreEqual(new[] { (1, new HighlightSpan(1, 2, HighlightCategory.Number)) }, pieces.ToArray());
    }
}
