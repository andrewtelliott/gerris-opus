using System.Globalization;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Syntax;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>G-105: errors, missing tokens and comments of a parsed tree, in document order, bounded and cancellable.</summary>
[TestClass]
public sealed class SyntaxFindingsTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Extract_MalformedFixture_YieldsExpectedKindsAndRanges()
    {
        var snapshot = FixtureSnapshot("malformed.cs");
        using var tree = (await new SyntaxParser(new GrammarStore()).ParseAsync("c-sharp", snapshot, TestContext.CancellationToken)).Value;

        var set = SyntaxFindings.Extract(tree).Value;

        var described = set.Findings.Select(f => $"{f.Kind} {f.NodeType} [{snapshot.GetText(f.Range)}]").ToArray();
        Assert.AreSequenceEqual(new[]
        {
            "Comment comment [// header comment]",
            "Error ERROR [=]",
            "Comment comment [/* block comment */]",
            "Error ERROR [(]",
        }, described);
        Assert.IsFalse(set.Truncated);
    }

    [TestMethod]
    public async Task Extract_MissingToken_ReportsEmptyRangeAtInsertionPoint()
    {
        var snapshot = TextBuffer.FromText("class A { void M() { int x = 1 } }").Snapshot;
        using var tree = (await new SyntaxParser(new GrammarStore()).ParseAsync("c-sharp", snapshot, TestContext.CancellationToken)).Value;

        var missing = SyntaxFindings.Extract(tree).Value.Findings.Where(f => f.Kind == SyntaxFindingKind.Missing).ToArray();

        Assert.AreEqual(1, missing.Length);
        Assert.IsTrue(missing[0].Range.IsEmpty);
        Assert.AreEqual(";", missing[0].NodeType);
        Assert.AreEqual("1", snapshot.GetText(missing[0].Range.Start - 1, 1));
    }

    [TestMethod]
    public async Task Extract_CleanFixture_ReportsNoErrorsOrMissingTokens()
    {
        using var tree = (await new SyntaxParser(new GrammarStore()).ParseAsync("c-sharp", FixtureSnapshot("greeter.cs"), TestContext.CancellationToken)).Value;

        var findings = SyntaxFindings.Extract(tree).Value.Findings;

        Assert.IsEmpty(findings.Where(f => f.Kind != SyntaxFindingKind.Comment));
        Assert.IsNotEmpty(findings, "greeter.cs contains comments.");
    }

    [TestMethod]
    public async Task Extract_MaxFindingsBelowCount_TruncatesAtBound()
    {
        var snapshot = FixtureSnapshot("malformed.cs");
        using var tree = (await new SyntaxParser(new GrammarStore()).ParseAsync("c-sharp", snapshot, TestContext.CancellationToken)).Value;

        var set = SyntaxFindings.Extract(tree, maxFindings: 2).Value;

        Assert.AreEqual(2, set.Findings.Count);
        Assert.IsTrue(set.Truncated);
        Assert.AreEqual("// header comment", snapshot.GetText(set.Findings[0].Range));
    }

    [TestMethod]
    public async Task Extract_MaxFindingsZero_ReturnsInvalidArgument()
    {
        using var tree = (await new SyntaxParser(new GrammarStore()).ParseAsync("c-sharp", FixtureSnapshot("malformed.cs"), TestContext.CancellationToken)).Value;

        var result = SyntaxFindings.Extract(tree, maxFindings: 0);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public async Task Extract_CancelledToken_ReturnsCancelled()
    {
        using var tree = (await new SyntaxParser(new GrammarStore()).ParseAsync("c-sharp", FixtureSnapshot("malformed.cs"), TestContext.CancellationToken)).Value;
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = SyntaxFindings.Extract(tree, cancellationToken: cancellation.Token);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
    }

    [TestMethod]
    [DataRow("c-sharp", "// line\n/* block */\nclass A { }\n", "Comment:comment[// line] | Comment:comment[/* block */]")]
    [DataRow("html", "<!-- html -->\n<div></div>\n", "Comment:comment[<!-- html -->]")]
    [DataRow("css", "/* css */\na { color: red; }\n", "Comment:comment[/* css */]")]
    [DataRow("javascript", "// line\n/* block */\nvar a = 1;\n", "Comment:comment[// line] | Comment:comment[/* block */]")]
    [DataRow("typescript", "// line\n/* block */\nlet a: number = 1;\n", "Comment:comment[// line] | Comment:comment[/* block */]")]
    [DataRow("tsx", "// line\n/* block */\nconst a = <div/>;\n", "Comment:comment[// line] | Comment:comment[/* block */]")]
    [DataRow("json", "{\n// line\n\"a\": 1\n/* block */\n}\n", "Comment:comment[// line] | Comment:comment[/* block */]")]
    [DataRow("python", "# line\nx = 1\n", "Comment:comment[# line]")]
    [DataRow("bash", "# line\necho hi\n", "Comment:comment[# line]")]
    [DataRow("razor", "@* razor comment *@\n<!-- html -->\n<p>x</p>\n", "Comment:razor_comment[@* razor comment *@] | Comment:html_comment[<!-- html -->]")]
    public async Task Extract_CommentsOfEachBundledGrammar_ReportsCommentNodeTypes(string grammar, string text, string expected)
    {
        var snapshot = TextBuffer.FromText(text).Snapshot;
        using var tree = (await new SyntaxParser(new GrammarStore()).ParseAsync(grammar, snapshot, TestContext.CancellationToken)).Value;

        var findings = SyntaxFindings.Extract(tree).Value.Findings;

        Assert.AreEqual(expected, string.Join(" | ", findings.Select(f => $"{f.Kind}:{f.NodeType}[{snapshot.GetText(f.Range)}]")));
    }

    private static TextSnapshot FixtureSnapshot(string fixture)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Syntax", "Fixtures", fixture));
        return TextBuffer.FromText(text).Snapshot;
    }
}
