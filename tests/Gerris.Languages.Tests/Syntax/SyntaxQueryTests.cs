using System.Globalization;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>G-103: bounded Tree-sitter query execution (captures, invalid queries, capture/match limits, cancellation).</summary>
[TestClass]
public sealed class SyntaxQueryTests
{
    /// <summary>Every ordered pair of numbers in an array: n numbers give n(n-1)/2 matches, most of them in progress at once.</summary>
    private const string PairsOfNumbers = "(array (number) @first (number) @second)";

    private const string EnumWithMember =
        "(enum_declaration name: (identifier) @enum body: (enum_member_declaration_list (enum_member_declaration name: (identifier) @member)))";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Execute_KnownCSharpQuery_ReturnsCaptureNamesNodeTypesAndSnapshotRanges()
    {
        var store = new GrammarStore();
        var text = Fixture("greeter.cs");
        using var tree = await ParseAsync(store, "c-sharp", text);
        using var query = SyntaxQuery.Compile(store, tree.GrammarId, """
            (class_declaration name: (identifier) @type)
            (method_declaration name: (identifier) @name)
            (enum_member_declaration name: (identifier) @member)
            """).Value;

        var result = query.Execute(tree, cancellationToken: TestContext.CancellationToken).Value;

        // The fixture has an emoji before the class, so these UTF-16 offsets differ from byte and code-point offsets.
        SyntaxCapture[] expected =
        [
            new("type", "identifier", Word(text, "Greeter", 7), 0, 0),
            new("name", "identifier", Word(text, "Greet(", 5), 1, 1),
            new("member", "identifier", Word(text, "Formal", 6), 2, 2),
            new("member", "identifier", Word(text, "Casual", 6), 2, 3),
        ];
        CollectionAssert.AreEqual(expected, result.Captures.ToList());
        Assert.IsFalse(result.Truncated);
        Assert.IsFalse(result.MatchLimitExceeded);
    }

    [TestMethod]
    public async Task Execute_TextPredicates_KeepOnlyTheMatchesTheyAccept()
    {
        var store = new GrammarStore();
        var text = Fixture("greeter.cs");
        using var tree = await ParseAsync(store, "c-sharp", text);
        using var query = SyntaxQuery.Compile(store, "c-sharp", """
            ((identifier) @private (#match? @private "^_"))
            ((identifier) @casual (#eq? @casual "Casual"))
            """).Value;

        var result = query.Execute(tree, cancellationToken: TestContext.CancellationToken).Value;

        Assert.AreEqual("_greeting _greeting Casual", Texts(text, result));
        Assert.AreEqual("private private casual", string.Join(" ", result.Captures.Select(c => c.Name)));
    }

    [TestMethod]
    [DataRow("(method_declaration name: (identifier) @name", "syntax", 44)]
    [DataRow("(no_such_node) @x", "node_type", 1)]
    [DataRow("(pair key: (string) @key)", "node_type", 1, DisplayName = "node types of another grammar (JSON)")]
    [DataRow("(method_declaration nope: (identifier) @n)", "field", 20)]
    [DataRow("((identifier) @a (#eq? @b \"x\"))", "capture", 24)]
    [DataRow("(method_declaration (compilation_unit) @x)", "structure", 20)]
    [DataRow("  \n", "syntax", 0, DisplayName = "blank query")]
    public void Compile_InvalidQuery_ReportsInvalidArgumentWithKindAndOffset(string text, string kind, int offset)
    {
        var store = new GrammarStore();

        var result = SyntaxQuery.Compile(store, "c-sharp", text);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error.Code);
        Assert.AreEqual(kind, result.Error.Details!["kind"], result.Error.Message);
        Assert.AreEqual(offset.ToString(CultureInfo.InvariantCulture), result.Error.Details["offset"], result.Error.Message);
        Assert.IsEmpty(store.Loaded, "A query that did not compile must not keep the grammar loaded.");
    }

    [TestMethod]
    public void Compile_ErrorAfterNonAsciiText_ReportsAUtf16OffsetIntoTheQueryText()
    {
        const string Text = "; ☕ 😀 café\n(no_such_node) @x";

        var result = SyntaxQuery.Compile(new GrammarStore(), "c-sharp", Text);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("node_type", result.Error.Details!["kind"]);
        Assert.AreEqual(Text.IndexOf("no_such_node", StringComparison.Ordinal).ToString(CultureInfo.InvariantCulture), result.Error.Details["offset"]);
        StringAssert.Contains(result.Error.Message, "'no_such_node'");
    }

    [TestMethod]
    [DataRow("((identifier) @a (#eq? @a))", DisplayName = "#eq? without a second argument")]
    [DataRow("((identifier) @a (#match? @a \"(\"))", DisplayName = "#match? with an invalid regular expression")]
    public void Compile_MalformedTextPredicate_ReportsInvalidArgumentInsteadOfThrowing(string text)
    {
        var store = new GrammarStore();

        var result = SyntaxQuery.Compile(store, "c-sharp", text);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error.Code);
        Assert.AreEqual("predicate", result.Error.Details!["kind"], result.Error.Message);
        Assert.IsFalse(result.Error.Details.ContainsKey("offset"));
        Assert.IsEmpty(store.Loaded);
    }

    [TestMethod]
    public void Compile_UnavailableGrammar_ReportsTheGrammarStoreError()
    {
        var result = SyntaxQuery.Compile(new GrammarStore(), "verilog", "(identifier) @id");

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, result.Error.Code);
        Assert.AreEqual(GrammarStore.GrammarUnavailable, result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task Execute_MaxCaptures_StopsAtAMatchBoundaryAndFlagsOnlyRealTruncation()
    {
        var store = new GrammarStore();
        var text = Fixture("greeter.cs");
        using var tree = await ParseAsync(store, "c-sharp", text);
        using var identifiers = SyntaxQuery.Compile(store, "c-sharp", "(identifier) @id").Value;
        using var members = SyntaxQuery.Compile(store, "c-sharp", EnumWithMember).Value;

        var exactFit = identifiers.Execute(tree, maxCaptures: 11, cancellationToken: TestContext.CancellationToken).Value;
        var firstFour = identifiers.Execute(tree, maxCaptures: 4, cancellationToken: TestContext.CancellationToken).Value;
        var bothMatches = members.Execute(tree, maxCaptures: 4, cancellationToken: TestContext.CancellationToken).Value;
        var oneWholeMatch = members.Execute(tree, maxCaptures: 3, cancellationToken: TestContext.CancellationToken).Value;

        Assert.AreEqual("System Demo Greeter _greeting Greet name _greeting name Tone Formal Casual", Texts(text, exactFit));
        Assert.IsFalse(exactFit.Truncated, "Nothing was left out when the last capture exactly fills the limit.");
        Assert.AreEqual("System Demo Greeter _greeting", Texts(text, firstFour));
        Assert.IsTrue(firstFour.Truncated);
        Assert.AreEqual("Tone Formal Tone Casual", Texts(text, bothMatches));
        Assert.AreEqual("0 0 1 1", string.Join(" ", bothMatches.Captures.Select(c => c.MatchIndex)));
        Assert.AreEqual("enum member enum member", string.Join(" ", bothMatches.Captures.Select(c => c.Name)));
        Assert.IsFalse(bothMatches.Truncated);
        Assert.AreEqual("Tone Formal", Texts(text, oneWholeMatch), "The second match has two captures and only one would fit.");
        Assert.IsTrue(oneWholeMatch.Truncated);
    }

    [TestMethod]
    public async Task Execute_MatchLimit_BoundsInProgressMatchesAndReportsWhenItWasExceeded()
    {
        var store = new GrammarStore();
        using var tree = await ParseAsync(store, "json", Numbers(50));
        using var query = SyntaxQuery.Compile(store, "json", PairsOfNumbers).Value;

        var unlimited = query.Execute(tree, matchLimit: int.MaxValue, cancellationToken: TestContext.CancellationToken).Value;
        var limited = query.Execute(tree, matchLimit: 4, cancellationToken: TestContext.CancellationToken).Value;

        Assert.HasCount(2 * (50 * 49 / 2), unlimited.Captures);
        Assert.IsFalse(unlimited.MatchLimitExceeded);
        Assert.IsTrue(limited.MatchLimitExceeded);
        Assert.IsLessThan(unlimited.Captures.Count, limited.Captures.Count);
        Assert.IsFalse(limited.Truncated, "Dropped in-progress matches are reported separately from the capture limit.");
    }

    [TestMethod]
    public async Task Execute_CancelledBeforeStart_ReturnsCancelled()
    {
        var store = new GrammarStore();
        using var tree = await ParseAsync(store, "json", Numbers(3));
        using var query = SyntaxQuery.Compile(store, "json", "(number) @n").Value;

        var result = query.Execute(tree, cancellationToken: new CancellationToken(canceled: true));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.Cancelled, result.Error.Code);
    }

    [TestMethod]
    public async Task Execute_CancelledWhileMatching_StopsInsteadOfFinishing()
    {
        var store = new GrammarStore();
        using var tree = await ParseAsync(store, "json", Numbers(1000));
        using var query = SyntaxQuery.Compile(store, "json", PairsOfNumbers).Value;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);

        // Unbounded, this execution reports 499,500 matches and takes seconds, so a token that fires after 50 ms is
        // not yet cancelled when the execution starts and fires long before it could finish.
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(50));
        var result = query.Execute(tree, maxCaptures: int.MaxValue, matchLimit: int.MaxValue, cancellationToken: cancellation.Token);

        Assert.IsFalse(result.IsSuccess, "The query ran to completion instead of stopping.");
        Assert.AreEqual(ErrorCodes.Cancelled, result.Error.Code);
    }

    [TestMethod]
    public async Task Execute_Range_ReturnsOnlyMatchesThatIntersectIt()
    {
        var store = new GrammarStore();
        var text = Fixture("greeter.cs");
        using var tree = await ParseAsync(store, "c-sharp", text);
        using var query = SyntaxQuery.Compile(store, "c-sharp", "(enum_member_declaration name: (identifier) @member)").Value;
        var formal = text.IndexOf("Formal", StringComparison.Ordinal);

        var whole = query.Execute(tree, TextRange.FromBounds(0, text.Length), cancellationToken: TestContext.CancellationToken).Value;
        var partOfFormal = query.Execute(tree, TextRange.FromStartLength(formal, 3), cancellationToken: TestContext.CancellationToken).Value;
        var emptyAtStart = query.Execute(tree, TextRange.Caret(0), cancellationToken: TestContext.CancellationToken).Value;
        var emptyInFormal = query.Execute(tree, TextRange.Caret(formal + 1), cancellationToken: TestContext.CancellationToken).Value;
        var outside = query.Execute(tree, TextRange.FromBounds(formal, text.Length + 1), cancellationToken: TestContext.CancellationToken);

        Assert.AreEqual("Formal Casual", Texts(text, whole));
        Assert.AreEqual("Formal", Texts(text, partOfFormal));
        Assert.IsEmpty(emptyAtStart.Captures, "An empty range at offset 0 must not turn into the whole document.");
        Assert.IsEmpty(emptyInFormal.Captures);
        Assert.IsFalse(outside.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, outside.Error.Code);
        Assert.AreEqual(SyntaxQuery.RangeOutsideText, outside.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task Execute_EmptyTreeOrQueryWithoutMatches_SucceedsWithNoCaptures()
    {
        var store = new GrammarStore();
        using var emptyTree = await ParseAsync(store, "c-sharp", string.Empty);
        using var tree = await ParseAsync(store, "c-sharp", Fixture("greeter.cs"));
        using var identifiers = SyntaxQuery.Compile(store, "c-sharp", "(identifier) @id").Value;
        using var lambdas = SyntaxQuery.Compile(store, "c-sharp", "(lambda_expression) @lambda").Value;
        using var noPatterns = SyntaxQuery.Compile(store, "c-sharp", "; a query with no patterns").Value;

        var inEmptyTree = identifiers.Execute(emptyTree, cancellationToken: TestContext.CancellationToken).Value;
        var inEmptyTreeRange = identifiers.Execute(emptyTree, TextRange.Caret(0), cancellationToken: TestContext.CancellationToken).Value;
        var noLambdas = lambdas.Execute(tree, cancellationToken: TestContext.CancellationToken).Value;
        var nothingAsked = noPatterns.Execute(tree, cancellationToken: TestContext.CancellationToken).Value;

        Assert.IsEmpty(inEmptyTree.Captures);
        Assert.IsEmpty(inEmptyTreeRange.Captures);
        Assert.IsEmpty(noLambdas.Captures);
        Assert.IsFalse(noLambdas.Truncated);
        Assert.IsEmpty(nothingAsked.Captures);
    }

    [TestMethod]
    public async Task Execute_TreeOfAnotherGrammar_IsRejected()
    {
        var store = new GrammarStore();
        using var tree = await ParseAsync(store, "json", Numbers(3));
        using var query = SyntaxQuery.Compile(store, "c-sharp", "(identifier) @id").Value;

        var result = query.Execute(tree, cancellationToken: TestContext.CancellationToken);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error.Code);
        Assert.AreEqual(SyntaxQuery.GrammarMismatch, result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task Dispose_Query_ReleasesItsGrammarAndRejectsFurtherUse()
    {
        var store = new GrammarStore();
        var query = SyntaxQuery.Compile(store, "json", "(number) @n").Value;
        CollectionAssert.AreEqual(new[] { "json" }, store.Loaded.ToList(), "The query itself keeps its grammar loaded.");

        var tree = await ParseAsync(store, "json", Numbers(3));
        var captured = query.Execute(tree, cancellationToken: TestContext.CancellationToken).Value.Captures.Count;
        tree.Dispose();
        var loadedWithoutTrees = store.Loaded.ToList();
        query.Dispose();
        query.Dispose();

        Assert.AreEqual(3, captured);
        CollectionAssert.AreEqual(new[] { "json" }, loadedWithoutTrees);
        Assert.IsTrue(query.IsDisposed);
        Assert.IsEmpty(store.Loaded, "Disposing the query must release the grammar.");
        using var other = await ParseAsync(store, "json", Numbers(3));
        Assert.ThrowsExactly<ObjectDisposedException>(() => { _ = query.Execute(other, cancellationToken: TestContext.CancellationToken); });
    }

    private async Task<SyntaxTree> ParseAsync(GrammarStore store, string grammarId, string text) =>
        (await new SyntaxParser(store).ParseAsync(grammarId, TextBuffer.FromText(text).Snapshot, TestContext.CancellationToken)).Value;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Syntax", "Fixtures", name));

    /// <summary>A JSON array of <paramref name="count"/> numbers.</summary>
    private static string Numbers(int count) => "[" + string.Join(",", Enumerable.Repeat("1", count)) + "]";

    /// <summary>The first <paramref name="length"/> characters of the first occurrence of <paramref name="anchor"/>.</summary>
    private static TextRange Word(string text, string anchor, int length) =>
        TextRange.FromStartLength(text.IndexOf(anchor, StringComparison.Ordinal), length);

    private static string Texts(string text, SyntaxQueryResult result) =>
        string.Join(" ", result.Captures.Select(c => text.Substring(c.Range.Start, c.Range.Length)));
}
