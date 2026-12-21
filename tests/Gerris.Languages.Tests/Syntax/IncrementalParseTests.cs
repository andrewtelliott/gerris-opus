using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>
/// G-101: incremental reparse. The oracle throughout is a parse from scratch of the same text: node types, fields,
/// offsets and points of the incremental tree must be identical to it.
/// </summary>
[TestClass]
public sealed class IncrementalParseTests
{
    private const int BatchesPerSeed = 60;
    private const int ChainsPerSeed = 40;

    private static readonly string[] CSharpFragments =
    [
        " ", "\n", "\r\n", "    ", "x", "value", "42", ";", ",", "{", "}", "(", ")", "\"", "// note 😀\n", "/* gap */",
        "// lone\rCR 😀\r", "\r",
        "\"text 😀\"", "int count = 1;\n", "public void Added() { }\r\n", "class Extra { }\n",
    ];

    private static readonly string[] JsonFragments =
    [
        " ", "\n", "\r\n", "1", "true", "null", ",", ":", "[", "]", "{", "}", "\"", "\"😀\"", "\"key\": 1,", "[1, 2]",
        "{ \"a\": null }",
    ];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("greeter.cs", "c-sharp", 1101)]
    [DataRow("greeter.cs", "c-sharp", 2202)]
    [DataRow("greeter.cs", "c-sharp", 3303)]
    [DataRow("settings.json", "json", 4404)]
    [DataRow("settings.json", "json", 5505)]
    public async Task ReparseAsync_RandomEditBatches_YieldTheTreeOfAFreshParseAfterEveryBatch(string fixture, string grammarId, int seed)
    {
        var parser = new SyntaxParser(new GrammarStore());
        var document = new Document(TextBuffer.FromText(Fixture(fixture)), DocumentFormat.Default);
        var fragments = grammarId == "json" ? JsonFragments : CSharpFragments;
        var random = new Random(seed);
        var tree = (await parser.ParseAsync(grammarId, document.Snapshot, TestContext.CancellationToken)).Value;
        try
        {
            var original = Layout(tree.Root);
            for (var step = 0; step < BatchesPerSeed; step++)
            {
                var before = document.Snapshot.GetText();
                var edits = RandomBatch(random, before, fragments);
                var change = document.ApplyEdits(document.Version, edits).Value;
                tree = await ReparseAndCompare(parser, tree, change, document.Snapshot,
                    $"seed {seed}, batch {step}: {Describe(edits)}; applied to:\n{before}");
            }

            // Undo hands out the inverse batches (ChangeReason.Undo), all the way back to the fixture.
            for (var step = 0; document.CanUndo; step++)
            {
                tree = await ReparseAndCompare(parser, tree, document.Undo().Value, document.Snapshot, $"seed {seed}, undo {step}");
            }

            Assert.AreEqual(original, Layout(tree.Root), "Undoing every batch leads back to the tree of the fixture.");
        }
        finally
        {
            tree.Dispose();
        }
    }

    [TestMethod]
    public async Task ReparseAsync_BatchWithEditsAtDocumentStartAndEndAndSeveralOnOneLine_MatchesAFreshParse()
    {
        const string text = "class A { int x = 1; int y = x + x; }\n";

        var hasError = await EditAndUndo("c-sharp", text,
            TextEdit.Insert(0, "using System;\n\n"),
            TextEdit.Replace(At(text, "x = 1"), 1, "total"),
            TextEdit.Replace(At(text, "x + x"), 1, "total"),
            TextEdit.Replace(At(text, "+ x") + 2, 1, "total"),
            TextEdit.Insert(text.Length, "\nenum Tone { Formal }\n"));

        Assert.IsFalse(hasError);
    }

    [TestMethod]
    public async Task ReparseAsync_DeletionsSpanningLines_MatchAFreshParse()
    {
        const string text =
            "class A\n{\n    int first = 1;\n\n    int second = 2;\n    int third = 3;\n}\n\nenum Tone\n{\n    Formal,\n    Casual,\n}\n";

        var hasError = await EditAndUndo("c-sharp", text,
            Swap(text, "first = 1;\n\n    int second = 2;\n    int ", ""),
            Swap(text, "Formal,\n    ", ""));

        Assert.IsFalse(hasError);
    }

    [TestMethod]
    public async Task ReparseAsync_CrLfDocumentWithEditsInsideLineBreaks_MatchesAFreshParse()
    {
        const string text = "using System;\r\n\r\nclass A\r\n{\r\n    int x = 1;\r\n    int y = 2;\r\n}\r\n";

        var hasError = await EditAndUndo("c-sharp", text,
            TextEdit.Insert(At(text, "\r\n\r\nclass") + 1, "// between CR and LF"),
            TextEdit.Insert(At(text, "class"), "// added\r\n"),
            Swap(text, "    int x = 1;\r\n", ""),
            TextEdit.Delete(At(text, "2;\r\n") + 3, 1), // only the LF: a lone CR stays in front of the brace
            TextEdit.Insert(text.Length, "enum E { }\r\n"));

        Assert.IsFalse(hasError);
    }

    [TestMethod]
    public async Task ReparseAsync_EditsAroundSurrogatePairs_MatchAFreshParse()
    {
        const string text = "// 😀 first 😀\nclass A { string s = \"😀\"; /* 😀 */ int after = 1; }\n";

        var hasError = await EditAndUndo("c-sharp", text,
            TextEdit.Delete(At(text, "😀"), 2),
            TextEdit.Insert(At(text, "\"😀\"") + 3, "😀😀"),
            TextEdit.Insert(At(text, " */"), "😀"),
            Swap(text, "after", "afterwards"));

        Assert.IsFalse(hasError);
    }

    [TestMethod]
    public async Task ReparseAsync_DocumentEmptyBeforeOrAfterTheEdit_MatchesAFreshParse()
    {
        const string json = "{ \"a\": [1, 2] }\n";

        var hasError = await EditAndUndo("python", string.Empty, TextEdit.Insert(0, "def f():\n    return 1\n"));
        await EditAndUndo("json", json, TextEdit.Delete(0, json.Length));

        Assert.IsFalse(hasError);
    }

    [TestMethod]
    public async Task ReparseAsync_EditsThatBreakTheSyntax_MatchAFreshParseIncludingItsErrors()
    {
        const string text = "class A\n{\n    void M()\n    {\n        var x = 1;\n    }\n\n    int y;\n}\n";

        var withoutBrace = await EditAndUndo("c-sharp", text, Swap(text, "    {\n", ""));
        var withStrayTokens = await EditAndUndo("c-sharp", text, TextEdit.Insert(At(text, "var x"), ") ("), Swap(text, "int y;", "int ;;"));

        Assert.IsTrue(withoutBrace);
        Assert.IsTrue(withStrayTokens);
    }

    /// <summary>
    /// What <c>ts_tree_edit</c> is told (bytes and points) hardly shows through a reparse, because edited nodes are
    /// parsed again; it shows in the edited old tree itself. With edits that stay inside tokens or inside whitespace
    /// the structure is unchanged, so every node of the edited tree must sit exactly where a fresh parse puts it.
    /// </summary>
    [TestMethod]
    public async Task ApplyEdits_BatchInsideTokensAndWhitespace_MovesTheOldTreesNodesToWhereAFreshParsePutsThem()
    {
        const string text =
            "// top 😀 comment\r\n" +
            "class Sample\r\n" +
            "{\r\n" +
            "    int total = 12345; /* 😀 no\rte */ int other = total;\n" +
            "\n" +
            "\n" +
            "    /* first\r\n       second\n       third */ int after = 1;\n" +
            "    string Name() => \"plain\";\n" +
            "}\n";
        var parser = new SyntaxParser(new GrammarStore());
        var document = new Document(TextBuffer.FromText(text), DocumentFormat.Default);
        using var original = (await parser.ParseAsync("c-sharp", document.Snapshot, TestContext.CancellationToken)).Value;
        var originalLayout = Layout(original.Root);
        var change = document.ApplyEdits(document.Version,
        [
            Swap(text, "p 😀 c", "p 😀😀 lo\tng c"), // a comment grows, with surrogate pairs
            Swap(text, "ampl", "ampleLonge"),
            Swap(text, "234", "2300000004"), // shifts the columns of everything after it on the line
            Swap(text, "😀 no\rte", "😀 no\rmulti\r\nline 😀\n  te"), // a one-line comment becomes three lines (the lone CR is no line break)
            Swap(text, "the", "THE_x"), // on what is now the last of those lines
            TextEdit.Insert(At(text, ";\n\n\n") + 3, "\r\n\t"), // inside the whitespace between two members
            Swap(text, "irst\r\n       second\n       thi", ""), // a three-line comment becomes one line
            Swap(text, "lai", "lai😀"),
        ]).Value;
        var newText = document.Snapshot.GetText();
        using var fresh = (await parser.ParseAsync("c-sharp", document.Snapshot, TestContext.CancellationToken)).Value;
        var copy = original.CopyNative();
        using var edited = NewTree(copy, newText);

        var error = SyntaxParser.ApplyEdits(copy, original.Snapshot, change.Edits, newText.Length);

        Assert.IsNull(error);
        Assert.IsFalse(fresh.Root.HasError, fresh.Root.Expression);
        Assert.AreEqual(Layout(fresh.Root), Layout(edited.RootNode));
        Assert.AreEqual(originalLayout, Layout(original.Root), "Editing the copy must not move the nodes of the tree it was copied from.");
    }

    [TestMethod]
    public async Task ReparseAsync_PreviousTree_StaysUnchangedAndOutlivesTheNewTree()
    {
        var store = new GrammarStore();
        var parser = new SyntaxParser(store);
        var text = Fixture("greeter.cs");
        var document = new Document(TextBuffer.FromText(text), DocumentFormat.Default);
        var previous = (await parser.ParseAsync("c-sharp", document.Snapshot, TestContext.CancellationToken)).Value;
        var previousLayout = Layout(previous.Root);
        var change = document.ApplyEdits(document.Version, [TextEdit.Insert(0, "using System.Text;\n"), Swap(text, "Greet(", "GreetEveryone(")]).Value;

        var next = (await parser.ReparseAsync(previous, change, document.Snapshot, TestContext.CancellationToken)).Value;

        Assert.AreEqual("GreetEveryone", MethodName(next));
        Assert.AreEqual("Greet", MethodName(previous), "The previous tree still describes the previous text.");
        Assert.AreEqual(previousLayout, Layout(previous.Root));
        Assert.AreEqual(text.Length, previous.Root.EndIndex);

        next.Dispose();

        Assert.AreEqual(previousLayout, Layout(previous.Root), "Disposing the new tree must not free nodes it shares with the previous one.");
        Assert.AreEqual("Greet", MethodName(previous));
        CollectionAssert.AreEqual(new[] { "c-sharp" }, store.Loaded.ToList());

        previous.Dispose();

        Assert.IsEmpty(store.Loaded);
    }

    [TestMethod]
    public async Task ReparseAsync_PreviousTreeDisposedAsSoonAsTheCallReturns_StillYieldsTheTreeOfAFreshParse()
    {
        var store = new GrammarStore();
        var parser = new SyntaxParser(store);
        var text = Fixture("greeter.cs");
        var document = new Document(TextBuffer.FromText(text), DocumentFormat.Default);
        var previous = (await parser.ParseAsync("c-sharp", document.Snapshot, TestContext.CancellationToken)).Value;
        var change = document.ApplyEdits(document.Version, [Swap(text, "Casual,", "Casual, Blunt,")]).Value;

        var reparsing = parser.ReparseAsync(previous, change, document.Snapshot, TestContext.CancellationToken);
        previous.Dispose(); // the only tree of the grammar: the reparse must hold its own lease and its own copy
        using var next = (await reparsing).Value;

        CollectionAssert.AreEqual(new[] { "c-sharp" }, store.Loaded.ToList());
        using var fresh = (await parser.ParseAsync("c-sharp", document.Snapshot, TestContext.CancellationToken)).Value;
        Assert.AreEqual(Layout(fresh.Root), Layout(next.Root));
        Assert.IsFalse(next.Root.HasError);
    }

    [TestMethod]
    public async Task ReparseAsync_CancelledOversizedOrMismatchedRequest_ReportsATypedErrorAndReleasesEverything()
    {
        var store = new GrammarStore();
        var parser = new SyntaxParser(store);
        var document = new Document(TextBuffer.FromText("{ \"a\": 1 }"), DocumentFormat.Default);
        var previous = (await parser.ParseAsync("json", document.Snapshot, TestContext.CancellationToken)).Value;
        var first = document.ApplyEdits(document.Version, [TextEdit.Insert(1, " \"b\": [2, 3],")]).Value;
        var afterFirst = document.Snapshot;
        var second = document.ApplyEdits(document.Version, [TextEdit.Delete(0, 1)]).Value;

        var cancelled = await parser.ReparseAsync(previous, first, afterFirst, new CancellationToken(canceled: true));
        var tooLong = await new SyntaxParser(store, maxLength: afterFirst.Length - 1).ReparseAsync(previous, first, afterFirst, TestContext.CancellationToken);
        var skippedAVersion = await parser.ReparseAsync(previous, second, document.Snapshot, TestContext.CancellationToken);
        using (var atTheLimit = (await new SyntaxParser(store, maxLength: afterFirst.Length).ReparseAsync(previous, first, afterFirst, TestContext.CancellationToken)).Value)
        {
            Assert.IsFalse(atTheLimit.Root.HasError);
        }

        Assert.AreEqual(ErrorCodes.Cancelled, cancelled.Error!.Code);
        Assert.AreEqual(ErrorCodes.LimitExceeded, tooLong.Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, skippedAVersion.Error!.Code);
        Assert.AreEqual(SyntaxParser.ChangeMismatch, skippedAVersion.Error.Details!["reason"]);
        Assert.AreEqual("document", previous.Root.Type);

        previous.Dispose();

        Assert.IsEmpty(store.Loaded, "A refused reparse must not keep the grammar loaded.");
        Assert.ThrowsExactly<ObjectDisposedException>(() => { _ = parser.ReparseAsync(previous, first, afterFirst, TestContext.CancellationToken); });
        Assert.IsEmpty(store.Loaded);
    }

    /// <summary>
    /// Parses <paramref name="text"/>, applies the batch through a <see cref="Document"/> and reparses incrementally,
    /// then undoes the batch and reparses again; each time the result must be the tree of a fresh parse.
    /// </summary>
    /// <returns>Whether the tree of the edited text has syntax errors.</returns>
    private async Task<bool> EditAndUndo(string grammarId, string text, params TextEdit[] edits)
    {
        var parser = new SyntaxParser(new GrammarStore());
        var document = new Document(TextBuffer.FromText(text), DocumentFormat.Default);
        var tree = (await parser.ParseAsync(grammarId, document.Snapshot, TestContext.CancellationToken)).Value;
        try
        {
            var original = Layout(tree.Root);
            tree = await ReparseAndCompare(parser, tree, document.ApplyEdits(document.Version, edits).Value, document.Snapshot, "after the edit");
            var hasError = tree.Root.HasError;
            tree = await ReparseAndCompare(parser, tree, document.Undo().Value, document.Snapshot, "after undoing the edit");
            Assert.AreEqual(original, Layout(tree.Root));
            return hasError;
        }
        finally
        {
            tree.Dispose();
        }
    }

    [TestMethod]
    [DataRow("greeter.cs", "c-sharp", 6606)]
    [DataRow("greeter.cs", "c-sharp", 7707)]
    [DataRow("settings.json", "json", 8808)]
    public async Task ReparseAsync_RandomEditChains_YieldTheTreeOfAFreshParseAfterEachChainInOneNativeParse(string fixture, string grammarId, int seed)
    {
        var parser = new SyntaxParser(new GrammarStore());
        var document = new Document(TextBuffer.FromText(Fixture(fixture)), DocumentFormat.Default);
        var fragments = grammarId == "json" ? JsonFragments : CSharpFragments;
        var random = new Random(seed);
        var tree = (await parser.ParseAsync(grammarId, document.Snapshot, TestContext.CancellationToken)).Value;
        try
        {
            for (var round = 0; round < ChainsPerSeed; round++)
            {
                // Each chain is 2 to 5 batches applied without a reparse in between, then one reparse for all of them.
                var steps = new List<SyntaxChangeStep>();
                for (var batch = random.Next(2, 6); batch > 0; batch--)
                {
                    var before = document.Snapshot;
                    var edits = RandomBatch(random, before.GetText(), fragments);
                    steps.Add(new SyntaxChangeStep(document.ApplyEdits(document.Version, edits).Value, before));
                }

                tree = await ReparseChainAndCompare(parser, tree, steps, document.Snapshot, $"seed {seed}, chain {round}");
            }
        }
        finally
        {
            tree.Dispose();
        }
    }

    /// <summary>Reparses a chain in one native parse, checks the result against a fresh parse of <paramref name="snapshot"/> and disposes <paramref name="previous"/>.</summary>
    private async Task<SyntaxTree> ReparseChainAndCompare(SyntaxParser parser, SyntaxTree previous, IReadOnlyList<SyntaxChangeStep> steps, TextSnapshot snapshot, string context)
    {
        using (previous)
        {
            var parsesBefore = parser.NativeParseCount;
            var incremental = (await parser.ReparseAsync(previous, steps, snapshot, TestContext.CancellationToken)).Value;
            Assert.AreEqual(parsesBefore + 1, parser.NativeParseCount, $"{context}: a chain costs one native parse.");
            using var fresh = (await parser.ParseAsync(previous.GrammarId, snapshot, TestContext.CancellationToken)).Value;
            Assert.AreEqual(fresh.Root.Expression, incremental.Root.Expression, context);
            Assert.AreEqual(Layout(fresh.Root), Layout(incremental.Root), context);
            return incremental;
        }
    }

    /// <summary>Reparses incrementally, checks the result against a fresh parse of <paramref name="snapshot"/> and disposes <paramref name="previous"/>.</summary>
    private async Task<SyntaxTree> ReparseAndCompare(SyntaxParser parser, SyntaxTree previous, DocumentChange change, TextSnapshot snapshot, string context)
    {
        using (previous)
        {
            var incremental = (await parser.ReparseAsync(previous, change, snapshot, TestContext.CancellationToken)).Value;
            using var fresh = (await parser.ParseAsync(previous.GrammarId, snapshot, TestContext.CancellationToken)).Value;
            Assert.AreEqual(fresh.Root.Expression, incremental.Root.Expression, context);
            Assert.AreEqual(Layout(fresh.Root), Layout(incremental.Root), context);
            return incremental;
        }
    }

    /// <summary>One to four disjoint edits in the coordinates of <paramref name="text"/>: insertions, deletions (often across lines) and replacements.</summary>
    private static List<TextEdit> RandomBatch(Random random, string text, string[] fragments)
    {
        var starts = new SortedSet<int>();
        for (var count = random.Next(1, 5); count > 0; count--)
        {
            starts.Add(Boundary(text, random.Next(text.Length + 1)));
        }

        var anchors = starts.ToArray();
        var edits = new List<TextEdit>(anchors.Length);
        for (var i = 0; i < anchors.Length; i++)
        {
            var limit = i + 1 < anchors.Length ? anchors[i + 1] : text.Length;
            var end = Boundary(text, Math.Min(limit, anchors[i] + random.Next(25)));
            var removed = random.Next(3) == 0 ? 0 : end - anchors[i];
            var inserted = removed > 0 && random.Next(2) == 0 ? string.Empty : fragments[random.Next(fragments.Length)];
            edits.Add(TextEdit.Replace(anchors[i], removed, inserted));
        }

        return edits;
    }

    /// <summary>Documents hold whole surrogate pairs, so no generated edit starts or ends inside one.</summary>
    private static int Boundary(string text, int offset) =>
        offset > 0 && offset < text.Length && char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1]) ? offset - 1 : offset;

    private static string Describe(IEnumerable<TextEdit> edits) =>
        string.Join(", ", edits.Select(e => $"{e.Range} -> \"{e.NewText.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)}\""));

    /// <summary>Every node with its type, offsets and points, one per line: equal layouts mean equal trees.</summary>
    private static string Layout(TreeSitter.Node root)
    {
        var layout = new StringBuilder();
        Append(root, 0);
        return layout.ToString();

        void Append(TreeSitter.Node node, int depth)
        {
            var start = node.StartPosition;
            var end = node.EndPosition;
            layout.Append(' ', depth).Append(CultureInfo.InvariantCulture,
                $"{node.Type}{(node.IsMissing ? " (missing)" : string.Empty)} [{node.StartIndex}, {node.EndIndex}) {start.Row}:{start.Column}-{end.Row}:{end.Column}\n");
            foreach (var child in node.Children)
            {
                Append(child, depth + 1);
            }
        }
    }

    private static string MethodName(SyntaxTree tree) =>
        tree.Root.NamedChildren.Single(c => c.Type == "class_declaration")
            .GetChildForField("body")!.NamedChildren.Single(c => c.Type == "method_declaration")
            .GetChildForField("name")!.Text;

    /// <summary>The offset of the only occurrence of <paramref name="needle"/>.</summary>
    private static int At(string text, string needle)
    {
        var offset = text.IndexOf(needle, StringComparison.Ordinal);
        Assert.AreNotEqual(-1, offset, $"'{needle}' is not in the text.");
        return offset;
    }

    /// <summary>Replaces the only occurrence of <paramref name="needle"/>.</summary>
    private static TextEdit Swap(string text, string needle, string replacement)
    {
        var offset = At(text, needle);
        Assert.AreEqual(offset, text.LastIndexOf(needle, StringComparison.Ordinal), $"'{needle}' occurs more than once.");
        return TextEdit.Replace(offset, needle.Length, replacement);
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Syntax", "Fixtures", name));

    /// <summary>
    /// The binding's internal <c>Tree(IntPtr, string)</c> constructor, bound as <c>SyntaxParser</c> binds it: lets a
    /// test read a native tree that was only edited. The tree takes ownership of the pointer.
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern TreeSitter.Tree NewTree(nint self, string source);
}
