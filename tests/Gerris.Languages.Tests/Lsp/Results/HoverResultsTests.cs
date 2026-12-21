using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>G-122: hover contents render as markup; plain text is escaped only when the output is markdown.</summary>
[TestClass]
public sealed class HoverResultsTests
{
    [TestMethod]
    public void Normalize_Null_ReturnsNull()
    {
        var result = HoverResults.Normalize(ResultTestJson.Parse("null"));

        Assert.IsTrue(result.IsSuccess);
        Assert.IsNull(result.Value);
    }

    [TestMethod]
    public void Normalize_BareStringContents_IsMarkdown()
    {
        var result = HoverResults.Normalize(ResultTestJson.Parse("""{"contents":"**bold**"}""")).Value!;

        Assert.IsTrue(result.Contents.IsMarkdown);
        Assert.AreEqual("**bold**", result.Contents.Text);
    }

    [TestMethod]
    public void Normalize_PlainTextMixedWithMarkdown_EscapesAngleBrackets()
    {
        var json = ResultTestJson.Parse("""{"contents":[{"kind":"plaintext","value":"List<int>"},{"kind":"markdown","value":"x"}]}""");

        var result = HoverResults.Normalize(json).Value!;

        Assert.AreEqual("List&lt;int&gt;\n\nx", result.Contents.Text);
    }

    [TestMethod]
    public void Normalize_PlainTextAlone_IsNotMarkdownAndNotEscaped()
    {
        var result = HoverResults.Normalize(ResultTestJson.Parse("""{"contents":{"kind":"plaintext","value":"a<b>"}}""")).Value!;

        Assert.IsFalse(result.Contents.IsMarkdown);
        Assert.AreEqual("a<b>", result.Contents.Text);
    }

    [TestMethod]
    public void Normalize_LanguageCodeBlockContainingBackticks_FenceIsLongerThanRun()
    {
        var json = ResultTestJson.Parse("""{"contents":{"language":"csharp","value":"x = \"```\""}}""");

        var result = HoverResults.Normalize(json).Value!;

        Assert.AreEqual("````csharp\nx = \"```\"\n````", result.Contents.Text);
    }

    [TestMethod]
    public void Normalize_RangePresent_ReturnsRange()
    {
        var json = ResultTestJson.Parse("""{"contents":"x","range":{"start":{"line":0,"character":1},"end":{"line":0,"character":4}}}""");

        var result = HoverResults.Normalize(json).Value!;

        Assert.AreEqual(new LspRange(new LspPosition(0, 1), new LspPosition(0, 4)), result.Range);
        Assert.AreEqual(0, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_MalformedRange_IsIgnoredAndCounted()
    {
        var json = ResultTestJson.Parse("""{"contents":"x","range":{"start":{"line":3,"character":0},"end":{"line":1,"character":0}}}""");

        var result = HoverResults.Normalize(json).Value!;

        Assert.IsNull(result.Range);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_MissingContents_ReturnsProviderFailure()
    {
        var result = HoverResults.Normalize(ResultTestJson.Parse("""{"range":null}"""));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
    }
}
