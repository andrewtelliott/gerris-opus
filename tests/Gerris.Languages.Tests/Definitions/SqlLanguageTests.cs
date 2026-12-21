using Gerris.Languages.Highlighting;
using static Gerris.Languages.Tests.Definitions.ShippedHighlight;

namespace Gerris.Languages.Tests.Definitions;

/// <summary>
/// G-146: SQL files are detected and colored by the bundled TextMate grammar. The definition configures no language
/// server, so nothing connects to a database and no database is needed to edit or color SQL.
/// </summary>
[TestClass]
public sealed class SqlLanguageTests
{
    [TestMethod]
    public void Detect_SqlFile_ReturnsSql()
    {
        Assert.AreEqual("sql", Registry.Detect("db/migrations/0001_init.sql").Id);
    }

    [TestMethod]
    public void Tokenize_QueryCommentsAndBlockCommentAcrossLines_ColorsTokens()
    {
        var lines = new[]
        {
            "-- orders by day",
            "SELECT day, COUNT(*) AS n",
            "FROM orders WHERE status = 'paid' LIMIT 10;",
            "/* multi",
            "line */ SELECT 1;",
        };

        var spans = Lines(Select("sql"), lines);

        AssertColored(lines[0], spans[0], "-- orders by day", HighlightCategory.Comment);
        AssertColored(lines[1], spans[1], "SELECT", HighlightCategory.Keyword);
        AssertColored(lines[1], spans[1], "COUNT", HighlightCategory.Function);
        AssertColored(lines[2], spans[2], "FROM", HighlightCategory.Keyword);
        AssertColored(lines[2], spans[2], "'paid'", HighlightCategory.String);
        AssertColored(lines[2], spans[2], "=", HighlightCategory.Operator);
        AssertColored(lines[2], spans[2], "10", HighlightCategory.Number);
        AssertColored(lines[3], spans[3], "/* multi", HighlightCategory.Comment);
        AssertColored(lines[4], spans[4], "line */", HighlightCategory.Comment);
        AssertColored(lines[4], spans[4], "SELECT", HighlightCategory.Keyword);
    }

    [TestMethod]
    public void Select_Sql_NeedsNoLanguageServerOrDatabase()
    {
        var sql = Registry.Find("sql");

        Assert.IsNotNull(sql);
        Assert.IsNull(sql.LanguageServer, "SQL configures no language server, so no database connection is started.");
        Assert.IsNull(sql.DebugAdapter);
        Assert.AreEqual(HighlightEngine.TextMate, Select("sql").Engine);
    }
}
