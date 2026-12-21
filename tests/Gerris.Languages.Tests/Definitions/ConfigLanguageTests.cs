using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using static Gerris.Languages.Tests.Definitions.ShippedHighlight;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>
/// G-155: INI, environment files, TOML, extensionless names and plain text. Plain text and every definition here
/// configure no language server. TOML has no bundled grammar and stays plain.
/// </summary>
[TestClass]
public sealed class ConfigLanguageTests
{
    [TestMethod]
    [DataRow("settings.ini", "ini")]
    [DataRow(".editorconfig", "ini")]
    [DataRow(".env", "dotenv")]
    [DataRow(".env.local", "dotenv")]
    [DataRow("apps/web/.env.production", "dotenv")]
    [DataRow("apps/web/.env.staging", "dotenv")]
    [DataRow(".env.sample", "dotenv")]
    [DataRow("Cargo.toml", "toml")]
    [DataRow("Makefile", "makefile")]
    [DataRow("build/GNUmakefile", "makefile")]
    [DataRow("tools/rules.mk", "makefile")]
    [DataRow(".gitignore", "gitignore")]
    [DataRow(".dockerignore", "gitignore")]
    public void Detect_ConfigOrExtensionlessName_ReturnsItsLanguage(string path, string expected)
    {
        Assert.AreEqual(expected, Registry.Detect(path).Id);
    }

    [TestMethod]
    public void Tokenize_IniSectionAndComment_ColorsSectionHeaderAndComment()
    {
        var lines = new[] { "; shared settings", "[core]", "name = demo" };

        var spans = Lines(Select("ini"), lines);

        Assert.AreEqual(HighlightEngine.TextMate, Select("ini").Engine);
        AssertColored(lines[0], spans[0], "; shared settings", HighlightCategory.Comment);
        AssertColored(lines[1], spans[1], "core", HighlightCategory.Heading);
    }

    [TestMethod]
    public void Tokenize_EnvironmentFile_ColorsTheCommentAndSection()
    {
        var lines = new[] { "[local]", "# secrets live elsewhere", "API_URL=https://example.test" };

        var spans = Lines(Select("dotenv"), lines);

        Assert.AreEqual(HighlightEngine.TextMate, Select("dotenv").Engine);
        AssertColored(lines[0], spans[0], "local", HighlightCategory.Heading);
        AssertColored(lines[1], spans[1], "# secrets live elsewhere", HighlightCategory.Comment);
    }

    [TestMethod]
    public void Tokenize_MakefileComment_ColorsTheComment()
    {
        var lines = new[] { "# build the binary" };

        var spans = Lines(Select("makefile"), lines);

        AssertColored(lines[0], spans[0], "# build the binary", HighlightCategory.Comment);
    }

    [TestMethod]
    public void Tokenize_GitignoreComment_ColorsTheComment()
    {
        var lines = new[] { "# local logs" };

        var spans = Lines(Select("gitignore"), lines);

        AssertColored(lines[0], spans[0], "# local logs", HighlightCategory.Comment);
    }

    [TestMethod]
    public void Tokenize_TomlFile_ColorsCommentTableKeyValueAndDate()
    {
        var lines = new[] { "# local settings", "[package]", "name = \"app\"", "port = 8080", "debug = true", "when = 1979-05-27" };

        var spans = Lines(Select("toml"), lines);

        Assert.AreEqual(HighlightEngine.TextMate, Select("toml").Engine);
        AssertColored(lines[0], spans[0], "# local settings", HighlightCategory.Comment);
        AssertColored(lines[1], spans[1], "package", HighlightCategory.Heading);
        AssertColored(lines[2], spans[2], "name", HighlightCategory.Variable);
        AssertColored(lines[2], spans[2], "\"app\"", HighlightCategory.String);
        AssertColored(lines[3], spans[3], "8080", HighlightCategory.Number);
        AssertColored(lines[4], spans[4], "true", HighlightCategory.Constant);
        AssertColored(lines[5], spans[5], "1979-05-27", HighlightCategory.Constant);
    }

    [TestMethod]
    public void Detect_UnknownName_IsPlainTextWithoutLanguageServer()
    {
        var language = Registry.Detect("notes.txt");

        Assert.AreSame(LanguageRegistry.PlainText, language);
        Assert.IsNull(language.LanguageServer, "Plain text never starts a language server.");
        Assert.AreEqual(HighlightEngine.Plain, Select("plaintext").Engine);
        Assert.IsEmpty(Lines(Select("plaintext"), "[not] ; highlighted # anything")[0]);
    }

    [TestMethod]
    public void Config_ProviderCapabilities_NoLanguageServerOrDebugAdapter()
    {
        foreach (var id in new[] { "ini", "dotenv", "toml", "makefile", "gitignore" })
        {
            var language = Registry.Find(id);

            Assert.IsNotNull(language, id);
            Assert.IsNull(language.LanguageServer, id);
            Assert.IsNull(language.DebugAdapter, id);
        }
    }
}
