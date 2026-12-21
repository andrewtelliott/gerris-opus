using Gerris.Core.Text;
using Gerris.Languages.Syntax;
using Gerris.Languages.Syntax.Injection;

namespace Gerris.Languages.Tests.Syntax.Injection;

/// <summary>G-108: HTML script/style and Razor code regions are routed to the right grammar and never overlap.</summary>
[TestClass]
public sealed class EmbeddedRegionFinderTests
{
    private const string Razor = """
        @model Page
        <p>@Model.Title</p>
        <script>var x = 1;</script>
        @if (Model.Ok) { <style>p { color: red; }</style> }
        @{ var y = 2; }
        """;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("type=\"module\"", "javascript")]
    [DataRow("", "javascript")]
    [DataRow("type=\"\"", "javascript")]
    [DataRow("type=\"application/json\"", "json")]
    [DataRow("type=\"importmap\"", "json")]
    [DataRow("type=\"text/template\"", null)]
    [DataRow("lang=\"ts\"", "typescript")]
    [DataRow("lang=\"tsx\"", "tsx")]
    [DataRow("lang=\"coffee\"", null)]
    public async Task Find_HtmlScriptAttributes_RoutesByTypeAndLang(string attributes, string? grammar)
    {
        const string body = "var a = 1;";
        var text = $"<script {attributes}>{body}</script>";

        var regions = await FindAsync("html", text);

        if (grammar is null)
        {
            Assert.AreEqual(0, regions.Count);
            return;
        }

        var region = regions.Single();
        Assert.AreEqual(grammar, region.Grammar);
        Assert.AreEqual(body, Slice(text, region.Range));
    }

    [TestMethod]
    public async Task Find_HtmlStyle_RoutesToCss()
    {
        const string text = "<style>p { color: red; }</style>";

        var region = (await FindAsync("html", text)).Single();

        Assert.AreEqual("css", region.Grammar);
        Assert.AreEqual("p { color: red; }", Slice(text, region.Range));
    }

    [TestMethod]
    public async Task Find_HtmlEmptyScript_ProducesNoRegion()
    {
        var regions = await FindAsync("html", "<script></script>");

        Assert.AreEqual(0, regions.Count);
    }

    [TestMethod]
    public async Task Find_RazorExpression_RoutesCodeToCSharpWithoutAt()
    {
        var text = "<p>@Model.Title</p>";

        var regions = await FindAsync("razor", text);

        Assert.IsTrue(regions.Any(r => r.Grammar == "c-sharp" && Slice(text, r.Range) == "Model.Title"));
    }

    [TestMethod]
    public async Task Find_RazorScriptElement_RoutesItsContentToJavaScript()
    {
        const string text = "@model Page\n<script>var x = 1;</script>";

        var regions = await FindAsync("razor", text);

        var script = regions.Single(r => r.Grammar == "javascript");
        Assert.AreEqual("var x = 1;", Slice(text, script.Range));
    }

    [TestMethod]
    public async Task Find_RazorScriptInsideIf_RoutesItsContentAndNotTheMarkupAsCSharp()
    {
        const string text = "@if (true) { <script>var z = 3;</script> }";

        var regions = await FindAsync("razor", text);

        Assert.AreEqual("var z = 3;", Slice(text, regions.Single(r => r.Grammar == "javascript").Range));
        Assert.IsFalse(regions.Any(r => r.Grammar == "c-sharp" && Slice(text, r.Range).Contains("<script")));
    }

    [TestMethod]
    public async Task Find_RazorBlockWithMarkup_CutsMarkupOutOfCSharp()
    {
        const string text = "@{ var n = 1; <b>inner</b> var m = 2; }";

        var regions = await FindAsync("razor", text);

        var csharp = regions.Where(r => r.Grammar == "c-sharp").Select(r => Slice(text, r.Range)).ToArray();
        Assert.IsTrue(csharp.Any(s => s.Contains("var n = 1;")));
        Assert.IsTrue(csharp.Any(s => s.Contains("var m = 2;")));
        Assert.IsFalse(csharp.Any(s => s.Contains("inner")));
    }

    [TestMethod]
    public async Task Find_RazorComment_ProducesNoRegion()
    {
        var regions = await FindAsync("razor", "@* var q = 1; *@");

        Assert.AreEqual(0, regions.Count);
    }

    [TestMethod]
    public async Task Find_HtmlDocument_RegionsAreSortedNonOverlappingAndInside()
    {
        const string text = "<script>var a;</script><p>x</p><style>p{}</style><script type=\"application/json\">{}</script>";

        var regions = await FindAsync("html", text);

        AssertPartition(text, regions);
        Assert.AreEqual(3, regions.Count);
    }

    [TestMethod]
    public async Task Find_RazorDocument_RegionsAreSortedNonOverlappingAndInside()
    {
        var regions = await FindAsync("razor", Razor);

        AssertPartition(Razor, regions);
        Assert.IsTrue(regions.Any(r => r.Grammar == "javascript"));
        Assert.IsTrue(regions.Any(r => r.Grammar == "css"));
        Assert.IsTrue(regions.Any(r => r.Grammar == "c-sharp"));
    }

    private static void AssertPartition(string text, IReadOnlyList<EmbeddedRegion> regions)
    {
        var previousEnd = 0;
        foreach (var region in regions)
        {
            Assert.IsTrue(region.Range.Length > 0, $"empty region {region.Range}");
            Assert.IsTrue(region.Range.Start >= previousEnd, $"{region.Range} overlaps or is unsorted");
            Assert.IsTrue(region.Range.FitsIn(text.Length), $"{region.Range} is outside the document");
            previousEnd = region.Range.End;
        }
    }

    private static string Slice(string text, TextRange range) => text.Substring(range.Start, range.Length);

    private async Task<IReadOnlyList<EmbeddedRegion>> FindAsync(string grammar, string text)
    {
        var snapshot = TextBuffer.FromText(text).Snapshot;
        var parsed = await new SyntaxParser(new GrammarStore()).ParseAsync(grammar, snapshot, TestContext.CancellationToken);
        using var tree = parsed.Value;
        return EmbeddedRegionFinder.Find(tree);
    }
}
