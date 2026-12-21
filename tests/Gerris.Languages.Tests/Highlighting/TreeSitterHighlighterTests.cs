using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Tests.Highlighting;

[TestClass]
public sealed class TreeSitterHighlighterTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Highlight_CSharpCommentKeywordsAndEscapedString_ProduceExactSpans()
    {
        const string text = "// greet\npublic class Greeter\n{\n    public string Say() => \"hi\\n\";\n}\n";
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "c-sharp", text);

        var result = highlighter.Highlight(tree).Value;

        Assert.AreEqual(string.Join("\n", new[]
        {
            "// greet:Comment",
            "public:Keyword",
            "class:Keyword",
            "Greeter:Type",
            "{:Punctuation",
            "public:Keyword",
            "string:Type",
            "Say:Function",
            "():Punctuation",
            "=>:Operator",
            "\"hi:String",
            "\\n:Escape",
            "\":String",
            ";:Punctuation",
            "}:Punctuation",
        }), string.Join("\n", Describe(text, result.Spans)));
    }

    [TestMethod]
    public async Task Highlight_OverlappingCaptures_ResolveToNonOverlappingSpansInTheSameOrderEveryTime()
    {
        const string text = "public class Greeter { string s = \"a\\tb\"; }\n";
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "c-sharp", text);

        var first = highlighter.Highlight(tree).Value.Spans;
        var second = highlighter.Highlight(tree).Value.Spans;

        CollectionAssert.AreEqual(first.ToList(), second.ToList());
        for (var i = 1; i < first.Count; i++)
        {
            Assert.IsTrue(first[i - 1].Start + first[i - 1].Length <= first[i].Start, $"Spans {i - 1} and {i} overlap.");
        }
    }

    [TestMethod]
    public async Task Highlight_RangeNarrowerThanCaptures_ClipsSpansToTheRange()
    {
        const string text = "// first line\n// second line\n";
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "c-sharp", text);
        var range = TextRange.FromBounds(text.IndexOf("second", StringComparison.Ordinal), text.Length - 1);

        var result = highlighter.Highlight(tree, range).Value;

        Assert.AreEqual(range, result.Queried);
        CollectionAssert.AreEqual(new[] { "second line:Comment" }, Describe(text, result.Spans));
    }

    [TestMethod]
    public async Task Highlight_RangeOutsideText_ReturnsInvalidArgument()
    {
        const string text = "class A { }\n";
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "c-sharp", text);

        var result = highlighter.Highlight(tree, TextRange.FromBounds(0, text.Length + 1));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void HasQuery_GrammarWithoutBundledQuery_ReturnsFalse()
    {
        Assert.IsFalse(TreeSitterHighlighter.HasQuery("embedded-template"));
    }

    [TestMethod]
    public async Task Highlight_GrammarWithoutBundledQuery_ReturnsProviderUnavailable()
    {
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "embedded-template", "<%= 1 %>\n");

        var result = highlighter.Highlight(tree);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("query_unavailable", result.Error!.Details!["reason"]);
    }

    [TestMethod]
    [DataRow("c-sharp", "// note\nclass A { }\n", "// note", HighlightCategory.Comment)]
    [DataRow("c-sharp", "// note\nclass A { }\n", "class", HighlightCategory.Keyword)]
    [DataRow("c-sharp", "class A { string s = \"hi\"; }\n", "\"hi\"", HighlightCategory.String)]
    [DataRow("python", "# note\ndef greet(name):\n    return \"hi\"\n", "# note", HighlightCategory.Comment)]
    [DataRow("python", "# note\ndef greet(name):\n    return \"hi\"\n", "def", HighlightCategory.Keyword)]
    [DataRow("python", "# note\ndef greet(name):\n    return \"hi\"\n", "return", HighlightCategory.Keyword)]
    [DataRow("python", "# note\ndef greet(name):\n    return \"hi\"\n", "\"hi\"", HighlightCategory.String)]
    [DataRow("javascript", "// note\nconst s = \"hi\";\n", "// note", HighlightCategory.Comment)]
    [DataRow("javascript", "// note\nconst s = \"hi\";\n", "const", HighlightCategory.Keyword)]
    [DataRow("javascript", "// note\nconst s = \"hi\";\n", "\"hi\"", HighlightCategory.String)]
    [DataRow("typescript", "// note\nconst s: string = \"hi\";\n", "// note", HighlightCategory.Comment)]
    [DataRow("typescript", "// note\nconst s: string = \"hi\";\n", "const", HighlightCategory.Keyword)]
    [DataRow("typescript", "// note\nconst s: string = \"hi\";\n", "\"hi\"", HighlightCategory.String)]
    [DataRow("tsx", "// note\nconst el = <div className=\"a\">hi</div>;\n", "// note", HighlightCategory.Comment)]
    [DataRow("tsx", "// note\nconst el = <div className=\"a\">hi</div>;\n", "const", HighlightCategory.Keyword)]
    [DataRow("tsx", "// note\nconst el = <div className=\"a\">hi</div>;\n", "div", HighlightCategory.Tag)]
    [DataRow("tsx", "// note\nconst el = <div className=\"a\">hi</div>;\n", "\"a\"", HighlightCategory.String)]
    [DataRow("json", "{\"name\": \"hi\", \"ok\": true}", "\"name\"", HighlightCategory.Property)]
    [DataRow("json", "{\"name\": \"hi\", \"ok\": true}", "\"hi\"", HighlightCategory.String)]
    [DataRow("json", "{\"name\": \"hi\", \"ok\": true}", "true", HighlightCategory.Constant)]
    [DataRow("bash", "# note\nif true; then echo \"hi\"; fi\n", "# note", HighlightCategory.Comment)]
    [DataRow("bash", "# note\nif true; then echo \"hi\"; fi\n", "if", HighlightCategory.Keyword)]
    [DataRow("bash", "# note\nif true; then echo \"hi\"; fi\n", "\"hi\"", HighlightCategory.String)]
    [DataRow("css", "/* note */\na { color: red; }\n", "/* note */", HighlightCategory.Comment)]
    [DataRow("css", "/* note */\na { color: red; }\n", "color", HighlightCategory.Property)]
    [DataRow("html", "<!-- note -->\n<p class=\"x\">hi</p>\n", "<!-- note -->", HighlightCategory.Comment)]
    [DataRow("html", "<!-- note -->\n<p class=\"x\">hi</p>\n", "class", HighlightCategory.Attribute)]
    [DataRow("html", "<!-- note -->\n<p class=\"x\">hi</p>\n", "\"x\"", HighlightCategory.String)]
    [DataRow("razor", "@using System\n<!-- note -->\n@{ var s = \"hi\"; }\n", "<!-- note -->", HighlightCategory.Comment)]
    [DataRow("razor", "@using System\n<!-- note -->\n@{ var s = \"hi\"; }\n", "@using System", HighlightCategory.Keyword)]
    [DataRow("razor", "@using System\n<!-- note -->\n@{ var s = \"hi\"; }\n", "\"hi\"", HighlightCategory.String)]
    public async Task Highlight_BundledGrammar_MapsTokenToCategoryWithExactSpan(string grammar, string text, string token, HighlightCategory category)
    {
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, grammar, text);

        var spans = highlighter.Highlight(tree).Value.Spans;

        var expected = new HighlightSpan(text.IndexOf(token, StringComparison.Ordinal), token.Length, category);
        Assert.Contains(expected, spans.ToList(), $"Expected {token} as {category} in {grammar}.");
    }

    private static async Task<SyntaxTree> ParseAsync(GrammarStore store, string grammar, string text)
    {
        var parsed = await new SyntaxParser(store).ParseAsync(grammar, TextBuffer.FromText(text).Snapshot, CancellationToken.None);
        return parsed.Value;
    }

    private static string[] Describe(string text, IReadOnlyList<HighlightSpan> spans) =>
        spans.Select(s => $"{text.Substring(s.Start, s.Length)}:{s.Category}").ToArray();
}
