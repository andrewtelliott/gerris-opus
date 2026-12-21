using Gerris.Languages.Highlighting;
using static Gerris.Languages.Tests.Definitions.ShippedHighlight;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>
/// G-153: MSBuild project and solution files are detected and colored. No schema-completion provider is configured
/// (no XML language server ships), so none is claimed; .sln has no bundled grammar and stays plain text.
/// </summary>
[TestClass]
public sealed class BuildLanguageTests
{
    [TestMethod]
    [DataRow("src/App/App.csproj", "msbuild")]
    [DataRow("src/App/Directory.Build.props", "msbuild")]
    [DataRow("Directory.Build.targets", "msbuild")]
    [DataRow("Directory.Packages.props", "msbuild")]
    [DataRow("App.sln", "solution")]
    [DataRow("App.slnx", "slnx")]
    public void Detect_BuildFile_ReturnsItsLanguage(string path, string expected)
    {
        Assert.AreEqual(expected, Registry.Detect(path).Id);
    }

    [TestMethod]
    public void Tokenize_CsprojContent_ColorsTagsAttributesStringsAndComments()
    {
        var lines = new[]
        {
            "<Project Sdk=\"Microsoft.NET.Sdk\">",
            "  <!-- shared -->",
            "  <PropertyGroup>",
            "    <TargetFramework>net10.0</TargetFramework>",
            "  </PropertyGroup>",
            "</Project>",
        };

        var spans = Lines(Select("msbuild"), lines);

        Assert.AreEqual(HighlightEngine.TextMate, Select("msbuild").Engine);
        AssertColored(lines[0], spans[0], "Project", HighlightCategory.Tag);
        AssertColored(lines[0], spans[0], "Sdk", HighlightCategory.Attribute);
        AssertColored(lines[0], spans[0], "Microsoft.NET.Sdk", HighlightCategory.String);
        AssertColored(lines[1], spans[1], "<!--", HighlightCategory.Comment);
        AssertColored(lines[1], spans[1], "-->", HighlightCategory.Comment);
        AssertColored(lines[2], spans[2], "PropertyGroup", HighlightCategory.Tag);
        AssertColored(lines[3], spans[3], "TargetFramework", HighlightCategory.Tag);
        AssertColored(lines[5], spans[5], "Project", HighlightCategory.Tag);
    }

    [TestMethod]
    public void Tokenize_SlnxContent_ColorsElementsAndAttributeValues()
    {
        var lines = new[] { "<Solution>", "  <Project Path=\"src/App/App.csproj\" />", "</Solution>" };

        var spans = Lines(Select("slnx"), lines);

        AssertColored(lines[0], spans[0], "Solution", HighlightCategory.Tag);
        AssertColored(lines[1], spans[1], "Project", HighlightCategory.Tag);
        AssertColored(lines[1], spans[1], "Path", HighlightCategory.Attribute);
        AssertColored(lines[1], spans[1], "src/App/App.csproj", HighlightCategory.String);
    }

    [TestMethod]
    public void Select_SlnFile_IsPlainTextBecauseNoGrammarIsBundled()
    {
        var selection = Select("solution");

        Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
        Assert.IsNull(selection.Reason);
        Assert.IsEmpty(Lines(selection, "Microsoft Visual Studio Solution File, Format Version 12.00")[0]);
    }

    [TestMethod]
    public void Msbuild_SchemaCompletion_NoProviderIsConfigured()
    {
        foreach (var id in new[] { "msbuild", "slnx" })
        {
            var language = Registry.Find(id);

            Assert.IsNotNull(language, id);
            Assert.IsNull(language.LanguageServer, $"{id} configures no XML language server, so it offers no schema completion.");
        }
    }
}
