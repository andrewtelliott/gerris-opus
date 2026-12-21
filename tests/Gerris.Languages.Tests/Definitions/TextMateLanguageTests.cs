using Gerris.Languages.Highlighting;
using static Gerris.Languages.Tests.Definitions.ShippedHighlight;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>
/// Detection and TextMate fallback coloring for SCSS, Less, PowerShell and XSLT, whose grammars TextMateSharp.Grammars
/// 2.0.3 ships. Sass and Vue have no bundled grammar: they are detected and stay plain text, without a reason.
/// No provider is configured for any of them.
/// </summary>
[TestClass]
public sealed class TextMateLanguageTests
{
    [TestMethod]
    [DataRow("site/app.scss", "scss")]
    [DataRow("site/app.less", "less")]
    [DataRow("site/app.sass", "sass")]
    [DataRow("site/App.vue", "vue")]
    [DataRow("transform/page.xsl", "xslt")]
    [DataRow("transform/page.xslt", "xslt")]
    [DataRow("scripts/build.ps1", "powershell")]
    [DataRow("scripts/Module.psm1", "powershell")]
    [DataRow("scripts/Data.psd1", "powershell")]
    public void Detect_StyleScriptOrMarkupFile_ReturnsItsLanguage(string path, string expected)
    {
        Assert.AreEqual(expected, Registry.Detect(path).Id);
    }

    [TestMethod]
    [DataRow("scss")]
    [DataRow("less")]
    public void Tokenize_StylesheetRule_ColorsThePropertyName(string languageId)
    {
        var lines = new[] { ".card {", "  color: red; // note", "}" };

        var spans = Lines(Select(languageId), lines);

        Assert.AreEqual(HighlightEngine.TextMate, Select(languageId).Engine);
        AssertColored(lines[1], spans[1], "color", HighlightCategory.Property);
    }

    [TestMethod]
    [DataRow("scss")]
    [DataRow("less")]
    public void Tokenize_StylesheetLineComment_ColorsTheComment(string languageId)
    {
        var lines = new[] { ".card {", "  color: red; // note", "}" };

        var spans = Lines(Select(languageId), lines);

        AssertColored(lines[1], spans[1], "// note", HighlightCategory.Comment);
    }

    [TestMethod]
    public void Tokenize_PowerShellCommentAndString_ColorsBoth()
    {
        var lines = new[] { "# list the output", "Write-Output \"done\"" };

        var spans = Lines(Select("powershell"), lines);

        Assert.AreEqual(HighlightEngine.TextMate, Select("powershell").Engine);
        AssertColored(lines[0], spans[0], "# list the output", HighlightCategory.Comment);
        AssertColored(lines[1], spans[1], "\"done\"", HighlightCategory.String);
    }

    [TestMethod]
    public void Tokenize_XsltTemplate_ColorsElementAndAttribute()
    {
        var lines = new[] { "<xsl:template match=\"/\">", "</xsl:template>" };

        var spans = Lines(Select("xslt"), lines);

        Assert.AreEqual(HighlightEngine.TextMate, Select("xslt").Engine);
        AssertColored(lines[0], spans[0], "template", HighlightCategory.Tag);
        AssertColored(lines[0], spans[0], "match", HighlightCategory.Attribute);
        AssertColored(lines[1], spans[1], "template", HighlightCategory.Tag);
    }

    [TestMethod]
    [DataRow("sass")]
    [DataRow("vue")]
    public void Select_LanguageWithoutBundledGrammar_IsPlainTextWithoutReason(string languageId)
    {
        var selection = Select(languageId);

        Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
        Assert.IsNull(selection.Reason);
        Assert.IsEmpty(Lines(selection, "<template><div>{{ msg }}</div></template>")[0]);
    }

    [TestMethod]
    [DataRow("scss")]
    [DataRow("less")]
    [DataRow("powershell")]
    [DataRow("xslt")]
    [DataRow("sass")]
    [DataRow("vue")]
    public void Definition_TextMateLanguage_ConfiguresNoLanguageServer(string id)
    {
        var language = Registry.Find(id);

        Assert.IsNotNull(language, id);
        Assert.IsNull(language.LanguageServer, id);
        Assert.IsNull(language.DebugAdapter, id);
    }
}
