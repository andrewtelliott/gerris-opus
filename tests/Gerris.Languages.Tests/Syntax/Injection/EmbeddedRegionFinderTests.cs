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

    private const string Component = """
        @page "/counter"
        @using System.Text
        @inject IClock Clock

        <h1>@Title</h1>
        <button @onclick="Increment">Go</button>
        @foreach (var item in Items)
        {
            <li>@item.Name</li>
        }

        @code {
            private string Title = "a } b";
            private string Verbatim = @"}";
            private char Brace = '}';
            // a comment with }
            /* and a block comment with } */
            private int count;
            private void Increment() { count++; }
        }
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
    public async Task Find_HtmlTagsNamedWithScriptOrStylePrefix_AreOrdinaryElements()
    {
        const string text = "<style-guide>p{}</style-guide><script-x>var a;</script-x><script>var b;</script>";

        var regions = await FindAsync("html", text);

        CollectionAssert.AreEqual(new[] { "javascript: var b;" }, Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_HtmlScriptContentWithPrefixedClosingTag_ContinuesUntilTheRealClose()
    {
        const string text = "<script>var a = 1;</script-x>var b;</script>";

        var regions = await FindAsync("html", text);

        CollectionAssert.AreEqual(new[] { "javascript: var a = 1;</script-x>var b;" }, Describe(text, regions));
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
    [DataRow("@page \"/x\"")]
    [DataRow("@using System.Text")]
    [DataRow("@inherits ComponentBase")]
    [DataRow("@inject IClock Clock")]
    [DataRow("@model Page")]
    [DataRow("@layout MainLayout")]
    [DataRow("@attribute [Authorize]")]
    [DataRow("@namespace Shop.Pages")]
    public async Task Find_RazorDirectiveLine_ProducesNoRegion(string directive)
    {
        var text = directive + "\n<p>x</p>";

        var regions = await FindAsync("razor", text);

        CollectionAssert.AreEqual(Array.Empty<string>(), Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_RazorUsingStatement_KeepsItsCSharpAndMarkup()
    {
        const string text = "@using (var f = X()) { <b>t</b> }";

        var regions = await FindAsync("razor", text);

        AssertRegions(new[] { "c-sharp: using (var f = X()) { ", "c-sharp:  }" }, Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_RazorUsingDirective_ProducesNoRegion()
    {
        const string text = "@using System.Linq\n<p>x</p>";

        var regions = await FindAsync("razor", text);

        CollectionAssert.AreEqual(Array.Empty<string>(), Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_RazorModelExpressionAtLineStart_KeepsItsCSharp()
    {
        const string text = "@model.Title\n<p>x</p>";

        var regions = await FindAsync("razor", text);

        AssertRegions(new[] { "c-sharp: model.Title" }, Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_RazorCodeBlock_YieldsTheBodyInsideTheBraces()
    {
        const string text = "@code {\n    void M() { }\n}\n";

        var regions = await FindAsync("razor", text);

        AssertRegions(new[] { "c-sharp: \n    void M() { }\n" }, Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_RazorFunctionsBlock_YieldsTheBodyInsideTheBraces()
    {
        const string text = "@functions { int N = 1; }";

        var regions = await FindAsync("razor", text);

        CollectionAssert.AreEqual(new[] { "c-sharp:  int N = 1; " }, Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_RazorUnclosedCodeBlock_RunsToTheEndOfTheDocument()
    {
        const string text = "@code {\n    void M() { }\n";

        var regions = await FindAsync("razor", text);

        CollectionAssert.AreEqual(new[] { "c-sharp: \n    void M() { }\n" }, Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_RazorCodeBlockInsideACSharpString_IsNotABlock()
    {
        const string text = "@{ var s = \"@code {\"; }";

        var regions = await FindAsync("razor", text);

        AssertRegions(new[] { "c-sharp: { var s = \"@code {\"; }" }, Describe(text, regions));
    }

    [TestMethod]
    public async Task Find_RazorComponent_YieldsTheExactRegions()
    {
        var regions = await FindAsync("razor", Component);

        AssertRegions(new[]
        {
            "c-sharp: Title",
            "c-sharp: Increment",
            "c-sharp: foreach (var item in Items)\n{\n    ",
            "c-sharp: item.Name",
            "c-sharp: \n}",
            "c-sharp: \n    private string Title = \"a } b\";\n    private string Verbatim = @\"}\";\n    private char Brace = '}';\n    // a comment with }\n    /* and a block comment with } */\n    private int count;\n    private void Increment() { count++; }\n",
        }, Describe(Component, regions));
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

    [TestMethod]
    public async Task Find_RazorComponent_RegionsAreSortedNonOverlappingAndInside()
    {
        var regions = await FindAsync("razor", Component);

        AssertPartition(Component, regions);
    }

    private static void AssertRegions(string[] expected, string[] actual) =>
        Assert.AreEqual(string.Join("\n---\n", expected), string.Join("\n---\n", actual));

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

    private static string[] Describe(string text, IReadOnlyList<EmbeddedRegion> regions) =>
        regions.Select(r => $"{r.Grammar}: {Slice(text, r.Range)}").ToArray();

    private static string Slice(string text, TextRange range) => text.Substring(range.Start, range.Length);

    private async Task<IReadOnlyList<EmbeddedRegion>> FindAsync(string grammar, string text)
    {
        var snapshot = TextBuffer.FromText(text).Snapshot;
        var parsed = await new SyntaxParser(new GrammarStore()).ParseAsync(grammar, snapshot, TestContext.CancellationToken);
        using var tree = parsed.Value;
        return EmbeddedRegionFinder.Find(tree);
    }
}
