using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using static Gerris.Languages.Tests.Definitions.ShippedHighlight;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>G-150: Markdown is detected, colored by its TextMate grammar (headings, links, fenced code) and has no providers.</summary>
[TestClass]
public sealed class MarkdownLanguageTests
{
    [TestMethod]
    [DataRow("README.md")]
    [DataRow("docs/guide.MARKDOWN")]
    public void Detect_MarkdownFile_ReturnsMarkdown(string path)
    {
        Assert.AreEqual("markdown", Registry.Detect(path).Id);
    }

    [TestMethod]
    public void Select_Markdown_UsesTheTextMateGrammarWithoutReason()
    {
        var selection = Select("markdown");

        Assert.AreEqual(HighlightEngine.TextMate, selection.Engine, $"{selection.Reason}");
        Assert.IsNull(selection.Reason);
    }

    [TestMethod]
    public void Tokenize_HeadingLinkAndFencedCode_ColorsEachAndEndsTheFence()
    {
        var lines = new[]
        {
            "# Release notes",
            "See [the docs](https://example.com/docs) for more.",
            "```csharp",
            "var count = 42;",
            "```",
            "after the fence",
        };

        var spans = Lines(Select("markdown"), lines);

        AssertColored(lines[0], spans[0], "Release notes", HighlightCategory.Heading);
        AssertColored(lines[1], spans[1], "the docs", HighlightCategory.Link);
        AssertColored(lines[1], spans[1], "https://example.com/docs", HighlightCategory.Link);
        AssertColored(lines[3], spans[3], "var", HighlightCategory.Keyword);
        AssertColored(lines[3], spans[3], "42", HighlightCategory.Number);
        Assert.IsEmpty(spans[5], "Text after the closing fence is ordinary Markdown again.");
    }

    [TestMethod]
    public void Markdown_ProviderCapabilities_NoLanguageServerOrDebugAdapter()
    {
        var markdown = Registry.Find("markdown");

        Assert.IsNotNull(markdown);
        Assert.IsNull(markdown.LanguageServer);
        Assert.IsNull(markdown.DebugAdapter);
    }
}
