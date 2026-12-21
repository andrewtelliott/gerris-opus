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

        var expected = new DocumentHighlightSpan(text.IndexOf(token, StringComparison.Ordinal), token.Length, category);
        Assert.Contains(expected, spans.ToList(), $"Expected {token} as {category} in {grammar}.");
    }

    [TestMethod]
    [DataRow("c-sharp", "public static async Task M() { var x = typeof(int); lock (o) { goto end; } yield return x; }\nclass K { event EventHandler E; delegate void D(); }\nunsafe { fixed (int* p = &x) { } } checked { } int i = sizeof(int) + default(int); object n = nameof(E);", "public static async var typeof lock goto yield return class event delegate unsafe fixed checked sizeof default nameof")]
    [DataRow("c-sharp", "global using System;\nrecord R(int A) where T : class { int P { get; init; } }\nclass C { int Q(object o) => o is int i and > 0 or < -1 ? 1 : 0; bool N(int x) => x is not 1; }\nvar q = from a in b where a > 0 select a;\nfile class F { required int R; }\nvar y = x with { A = 1 };", "global using record where class get init class is and or is not var from in where select file class required var with")]
    [DataRow("javascript", "export async function f() { const a = await x; let b = new Map(); for (const k of m) { yield k; } }\nclass C extends D { static get v() { return typeof this; } set v(x) { delete this.v; } }\nif (a instanceof B) { debugger; } else { void 0; } with (o) { }", "export async function const await let new for const of yield class extends static get return typeof set delete if instanceof debugger else void with")]
    [DataRow("typescript", "abstract class C<T> implements I { private readonly x: number = 1; declare y: string; }\ntype U = keyof T; interface I { }\nlet v = 1 as const satisfies number; export enum E { A }", "abstract class implements private readonly declare type keyof interface let as const satisfies export enum")]
    [DataRow("python", "async def f(x: int) -> int:\n    match x:\n        case 1:\n            return x\n    with open(y) as z:\n        pass\n    try:\n        raise E from None\n    except E:\n        del q\n    global g\n    assert x\n    return not x and y or z is None\n    lambda: 0\n    yield x", "async def match case return with as pass try raise from except del global assert return not and or is lambda yield")]
    [DataRow("bash", "if true; then echo a; elif false; then echo b; else echo c; fi\nfor i in a b; do echo $i; done\ncase x in y) echo z;; esac\nuntil false; do :; done\nselect s in a; do echo $s; done\nfunction f { local v=1; export w; }", "if then elif then else fi for in do done case in esac until do done select in do done function local export")]
    [DataRow("css", "@media screen { a { color: red; } }\n@import url(x.css);\n@keyframes spin { from { top: 0 } }", "@media @import @keyframes")]
    public async Task Highlight_KeywordLine_ColorsEveryKeywordToken(string grammar, string text, string keywords)
    {
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, grammar, text);

        var spans = highlighter.Highlight(tree).Value.Spans;

        var colored = spans.Where(s => s.Category == HighlightCategory.Keyword).Select(s => text.Substring(s.Start, s.Length));
        Assert.AreEqual(keywords, string.Join(" ", colored), $"Keyword tokens differ in {grammar}.");
    }

    [TestMethod]
    public async Task Highlight_CSharpTypeUsages_ColorsEveryTypeNameAsType()
    {
        const string text = "class C : Base<Item> { Item f; List<int> xs = new Widget(); Result M(Arg a) { return (Cast)a; } }";
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "c-sharp", text);

        var spans = highlighter.Highlight(tree).Value.Spans;

        var types = spans.Where(s => s.Category == HighlightCategory.Type).Select(s => text.Substring(s.Start, s.Length));
        Assert.AreEqual("C Base Item Item List int Widget Result Arg Cast", string.Join(" ", types));
    }

    [TestMethod]
    public async Task Highlight_MultiLineComment_SplitsIntoPerLineSpansWithCrlf()
    {
        const string text = "/* a\r\nb */\r\nx";
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "c-sharp", text);

        var pieces = DocumentHighlights.SplitByLine(text, highlighter.Highlight(tree).Value.Spans);

        CollectionAssert.AreEqual(
            new[] { (0, new HighlightSpan(0, 4, HighlightCategory.Comment)), (1, new HighlightSpan(0, 4, HighlightCategory.Comment)) },
            pieces.Where(p => p.Span.Category == HighlightCategory.Comment).ToArray());
    }

    [TestMethod]
    public async Task Highlight_SecondLineType_ReturnsAbsoluteOffset()
    {
        const string text = "int a;\nstring b;";
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "c-sharp", text);

        var spans = highlighter.Highlight(tree).Value.Spans;

        var second = new DocumentHighlightSpan(text.IndexOf("string", StringComparison.Ordinal), 6, HighlightCategory.Type);
        Assert.Contains(second, spans.ToList());
    }

    [TestMethod]
    public async Task Highlight_CSharpInterpolationHole_ColoursHoleAsCodeNotString()
    {
        const string text = "var s = $\"a{name}b\";";
        var store = new GrammarStore();
        using var highlighter = new TreeSitterHighlighter(store);
        using var tree = await ParseAsync(store, "c-sharp", text);

        var spans = Describe(text, highlighter.Highlight(tree).Value.Spans);

        CollectionAssert.Contains(spans, "{name}:Variable");
        CollectionAssert.DoesNotContain(spans, "{name}:String");
    }

    private static async Task<SyntaxTree> ParseAsync(GrammarStore store, string grammar, string text)
    {
        var parsed = await new SyntaxParser(store).ParseAsync(grammar, TextBuffer.FromText(text).Snapshot, CancellationToken.None);
        return parsed.Value;
    }

    private static string[] Describe(string text, IReadOnlyList<DocumentHighlightSpan> spans) =>
        spans.Select(s => $"{text.Substring(s.Start, s.Length)}:{s.Category}").ToArray();
}
