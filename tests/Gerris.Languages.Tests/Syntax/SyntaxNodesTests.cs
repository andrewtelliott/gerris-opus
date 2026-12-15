using System.Globalization;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>G-104: syntax nodes as compact values with ids scoped to one document version.</summary>
[TestClass]
public sealed class SyntaxNodesTests
{
    /// <summary>CRLF line ends, and a non-BMP character (two UTF-16 code units) before most of the nodes.</summary>
    private const string CSharp =
        "using System;\r\n\r\n// Greets 😀 people.\r\npublic class Greeter\r\n{\r\n" +
        "    private readonly string _greeting = \"Hello 🌍\";\r\n\r\n" +
        "    public string Greet(string name) => _greeting + name;\r\n}\r\n";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Ids_OfTheSameNodesInAnotherVersion_DifferAndAreRejectedAsStale()
    {
        using var oldTree = await ParseAsync("c-sharp", CSharp);
        using var newTree = await ParseAsync("c-sharp", CSharp.Replace("Greeter", "Welcomer", StringComparison.Ordinal));
        using var newTreeAgain = await ParseAsync("c-sharp", CSharp.Replace("Greeter", "Welcomer", StringComparison.Ordinal));
        var old = new SyntaxNodes(DocumentVersion.Initial, oldTree);
        var current = new SyntaxNodes(DocumentVersion.Initial.Next(), newTree);

        var oldIds = Walk(old).Select(n => n.Id).ToList();
        var currentNodes = Walk(current);
        var currentIds = currentNodes.Select(n => n.Id).ToList();

        // Renaming the class keeps the tree's shape, so the paths agree and only the version tells the ids apart.
        CollectionAssert.AreEqual(oldIds.Select(PathOf).ToList(), currentIds.Select(PathOf).ToList());
        Assert.IsEmpty(oldIds.Intersect(currentIds));
        foreach (var id in oldIds)
        {
            Assert.AreEqual(ErrorCodes.StaleVersion, current.Get(id).Error!.Code, id);
            Assert.AreEqual(ErrorCodes.StaleVersion, current.Children(id).Error!.Code, id);
            Assert.AreEqual(ErrorCodes.StaleVersion, current.Parent(id).Error!.Code, id);
        }

        var stale = current.Get(oldIds[^1]).Error!;
        Assert.AreEqual("1", stale.Details!["expected"]);
        Assert.AreEqual("2", stale.Details["actual"]);
        Assert.AreEqual(ErrorCodes.StaleVersion, old.Get(currentIds[^1]).Error!.Code, "An id of a newer version is just as foreign.");

        // Within the version the ids are stable: another parse of the same text describes every node identically.
        CollectionAssert.AreEqual(currentNodes, Walk(new SyntaxNodes(current.Version, newTreeAgain)));
        foreach (var node in currentNodes)
        {
            Assert.AreEqual(node, current.Get(node.Id).Value);
        }
    }

    [TestMethod]
    public async Task ChildrenAndParent_ForEveryNode_RoundTripAndAgreeWithTheTree()
    {
        using var tree = await ParseAsync("c-sharp", CSharp);
        var nodes = new SyntaxNodes(DocumentVersion.FromValue(42), tree);

        var root = nodes.Root().Value;
        var all = Walk(nodes);

        Assert.AreEqual("42:", root.Id);
        Assert.AreEqual("compilation_unit", root.Type);
        Assert.IsFalse(root.HasError, tree.Root.ToString());
        Assert.IsNull(root.FieldName);
        Assert.IsNull(nodes.Parent(root.Id).Value, "The root has no parent.");
        Assert.HasCount(tree.Root.DescendantCount, all, "Paging through children must reach every node of the tree exactly once.");
        Assert.HasCount(all.Count, all.Select(n => n.Id).Distinct().ToList());
        foreach (var node in all)
        {
            // The id's path, followed through the binding's own child lists, leads to the node that was described.
            var native = NativeNode(tree, node.Id);
            Assert.AreEqual(native.Type, node.Type, node.Id);
            Assert.AreEqual(native.IsNamed, node.IsNamed, node.Id);
            Assert.AreEqual(TextRange.FromBounds(native.StartIndex, native.EndIndex), node.Range, node.Id);
            Assert.AreEqual(native.Children.Count, node.ChildCount, node.Id);

            Assert.AreEqual(node, nodes.Get(node.Id).Value);
            foreach (var child in ChildrenOf(nodes, node))
            {
                Assert.AreEqual(node, nodes.Parent(child.Id).Value, child.Id);
            }
        }

        var type = all.Single(n => n.Type == "class_declaration");
        var parts = ChildrenOf(nodes, type);
        var body = parts.Single(n => n.FieldName == "body");
        Assert.AreEqual("identifier", parts.Single(n => n.FieldName == "name").Type);
        Assert.AreEqual("field_declaration method_declaration", string.Join(" ", ChildrenOf(nodes, body).Where(n => n.IsNamed).Select(n => n.Type)));
        Assert.AreEqual("{ }", string.Join(" ", ChildrenOf(nodes, body).Where(n => !n.IsNamed).Select(n => n.Type)));
    }

    [TestMethod]
    public async Task Range_OfEveryNode_SelectsItsTextInTheSnapshotAcrossCrLfAndSurrogatePairs()
    {
        var snapshot = TextBuffer.FromText(CSharp).Snapshot;
        using var tree = await ParseAsync("c-sharp", CSharp);
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);

        var all = Walk(nodes);

        foreach (var node in all)
        {
            Assert.IsTrue(node.Range.FitsIn(snapshot.Length), node.Id);
            if (!node.IsNamed && node.ChildCount == 0)
            {
                // Anonymous tokens are named after their text: "class", "{", "=>" …
                Assert.AreEqual(node.Type, snapshot.GetText(node.Range), node.Id);
            }

            // Children lie inside their parent, in document order, without overlapping.
            var end = node.Range.Start;
            foreach (var child in ChildrenOf(nodes, node))
            {
                Assert.IsGreaterThanOrEqualTo(end, child.Range.Start, child.Id);
                end = child.Range.End;
            }

            Assert.IsLessThanOrEqualTo(node.Range.End, end, node.Id);
        }

        Assert.AreEqual(
            "System Greeter _greeting Greet name _greeting name",
            string.Join(" ", all.Where(n => n.Type == "identifier").OrderBy(n => n.Range.Start).Select(n => snapshot.GetText(n.Range))));
        Assert.AreEqual("\"Hello 🌍\"", snapshot.GetText(all.Single(n => n.Type == "string_literal").Range));
        Assert.AreEqual("// Greets 😀 people.", snapshot.GetText(all.Single(n => n.Type == "comment").Range).TrimEnd('\r'));
    }

    [TestMethod]
    public async Task Enclosing_OffsetOrRange_FindsTheSmallestNamedNodeAroundIt()
    {
        using var tree = await ParseAsync("c-sharp", CSharp);
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);
        var root = nodes.Root().Value;
        TextRange Find(string text) => TextRange.FromStartLength(CSharp.IndexOf(text, StringComparison.Ordinal), text.Length);

        var name = nodes.Enclosing(Find("Greeter")).Value;
        var insideName = nodes.Enclosing(Find("eeter").Start).Value;
        var twoMembers = nodes.Enclosing(TextRange.FromBounds(Find("private").Start, Find("name;").End)).Value;
        var onTheBrace = nodes.Enclosing(CSharp.IndexOf('{')).Value;
        var everything = nodes.Enclosing(TextRange.FromBounds(0, CSharp.Length)).Value;
        var atTheEnd = nodes.Enclosing(CSharp.Length).Value;

        Assert.AreEqual("identifier", name.Type);
        Assert.AreEqual("name", name.FieldName);
        Assert.AreEqual(Find("Greeter"), name.Range);
        Assert.AreEqual(name, insideName);
        Assert.AreEqual("body", twoMembers.FieldName);
        Assert.AreEqual("class_declaration", nodes.Parent(twoMembers.Id).Value!.Type);
        Assert.AreEqual(twoMembers, onTheBrace, "A caret on an anonymous token selects the named node that holds it.");
        Assert.AreEqual(root, everything);
        Assert.AreEqual(root, atTheEnd);
        Assert.AreEqual(name, nodes.Get(name.Id).Value, "The id of an enclosing node is an ordinary node id.");

        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Enclosing(-1).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Enclosing(CSharp.Length + 1).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Enclosing(TextRange.FromBounds(0, CSharp.Length + 1)).Error!.Code);
    }

    [TestMethod]
    public async Task Enclosing_EveryCaretAndManyRanges_MatchesTheDeepestNamedNodeCoveringThem()
    {
        using var tree = await ParseAsync("c-sharp", CSharp);
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);
        var all = Walk(nodes);

        foreach (var length in new[] { 0, 1, 2, 9, 40 })
        {
            for (var start = 0; start + length <= CSharp.Length; start++)
            {
                var range = TextRange.FromStartLength(start, length);

                // Nodes that hold the first character of the range and reach its end are nested in one another,
                // so the deepest named one is the smallest; the root answers when there is none.
                var expected = all
                    .Where(n => n.IsNamed && n.Range.Start <= range.Start && n.Range.End > range.Start && n.Range.End >= range.End)
                    .DefaultIfEmpty(all[0])
                    .MaxBy(n => PathOf(n.Id).Count(c => c == '.') + (PathOf(n.Id).Length > 0 ? 1 : 0));

                Assert.AreEqual(expected, nodes.Enclosing(range).Value, range.ToString());
            }
        }
    }

    [TestMethod]
    public async Task Children_Paged_ReturnEveryChildOnceInOrder()
    {
        var text = "[" + string.Join(", ", Enumerable.Range(0, 25)) + "]";
        var snapshot = TextBuffer.FromText(text).Snapshot;
        using var tree = await ParseAsync("json", text);
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);
        var array = nodes.Children(nodes.Root().Value.Id).Value.Nodes.Single();

        var pages = new List<SyntaxNodePage>();
        for (var offset = 0; offset < array.ChildCount; offset += 10)
        {
            pages.Add(nodes.Children(array.Id, offset, 10).Value);
        }

        var paged = pages.SelectMany(p => p.Nodes).ToList();
        var atTheEnd = nodes.Children(array.Id, 51, 10).Value;
        var farPast = nodes.Children(array.Id, int.MaxValue, int.MaxValue).Value;
        var ofALeaf = nodes.Children(paged[1].Id).Value;

        Assert.AreEqual("1:0", array.Id);
        Assert.AreEqual(51, array.ChildCount, "'[', 25 numbers, 24 commas and ']'.");
        CollectionAssert.AreEqual(new[] { 10, 10, 10, 10, 10, 1 }, pages.Select(p => p.Nodes.Count).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 10, 20, 30, 40, 50 }, pages.Select(p => p.Offset).ToArray());
        CollectionAssert.AreEqual(new[] { true, true, true, true, true, false }, pages.Select(p => p.HasMore).ToArray());
        Assert.IsTrue(pages.All(p => p.Total == 51));
        CollectionAssert.AreEqual(Enumerable.Range(0, 51).Select(i => $"1:0.{i}").ToList(), paged.Select(n => n.Id).ToList());
        CollectionAssert.AreEqual(
            Enumerable.Range(0, 25).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList(),
            paged.Where(n => n.Type == "number").Select(n => snapshot.GetText(n.Range)).ToList());
        CollectionAssert.AreEqual(paged, nodes.Children(array.Id).Value.Nodes.ToList(), "The default page holds all 51 children.");

        Assert.IsEmpty(atTheEnd.Nodes);
        Assert.AreEqual(51, atTheEnd.Total);
        Assert.IsFalse(atTheEnd.HasMore);
        Assert.IsEmpty(farPast.Nodes);
        Assert.IsFalse(farPast.HasMore);
        Assert.AreEqual("number", paged[1].Type);
        Assert.IsEmpty(ofALeaf.Nodes);
        Assert.AreEqual(0, ofALeaf.Total);
        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Children(array.Id, -1, 10).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Children(array.Id, 0, 0).Error!.Code);
    }

    [TestMethod]
    public async Task Children_LimitAboveTheMaximum_IsReducedToTheMaximumPageSize()
    {
        using var tree = await ParseAsync("json", "[" + string.Join(",", Enumerable.Range(0, 600)) + "]");
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);

        var first = nodes.Children("1:0", 0, int.MaxValue).Value;
        var second = nodes.Children("1:0", first.Nodes.Count, int.MaxValue).Value;

        Assert.AreEqual(1201, first.Total);
        Assert.HasCount(SyntaxNodes.MaxPageSize, first.Nodes);
        Assert.IsTrue(first.HasMore);
        Assert.HasCount(201, second.Nodes);
        Assert.IsFalse(second.HasMore);
        Assert.AreEqual("1:0.1000", second.Nodes[0].Id);
        Assert.AreEqual("1:0.1200", second.Nodes[^1].Id);
        Assert.AreEqual("]", second.Nodes[^1].Type);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("1")]
    [DataRow("abc")]
    [DataRow(":0")]
    [DataRow("1:0.")]
    [DataRow("1:.0")]
    [DataRow("1:0..1")]
    [DataRow("1:-1")]
    [DataRow("1:a")]
    [DataRow("1:0:0")]
    [DataRow("1;0")]
    [DataRow("01:0")]
    [DataRow("1:00")]
    [DataRow("1: 0")]
    [DataRow("1:0 ")]
    [DataRow("+1:0")]
    [DataRow("１:0")]
    [DataRow("1:0.99999999999")]
    [DataRow("99999999999999999999:0")]
    [DataRow("9:0.")]
    public async Task Lookup_MalformedId_IsAnInvalidArgumentWhateverVersionItNames(string id)
    {
        using var tree = await ParseAsync("json", "[1, [2]]");
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);

        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Get(id).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Children(id).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Parent(id).Error!.Code);
    }

    [TestMethod]
    [DataRow("1:1", DisplayName = "second child of a root with one child")]
    [DataRow("1:0.5", DisplayName = "one past the last child")]
    [DataRow("1:0.1.0", DisplayName = "child of a leaf")]
    [DataRow("1:0.3.3", DisplayName = "one past the last child of a nested node")]
    [DataRow("1:0.2147483647", DisplayName = "largest index")]
    [DataRow("1:0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0", DisplayName = "deeper than the tree")]
    public async Task Lookup_PathThatLeavesTheTree_IsNotFound(string id)
    {
        using var tree = await ParseAsync("json", "[1, [2]]");
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);

        Assert.AreEqual("2", TextBuffer.FromText("[1, [2]]").Snapshot.GetText(nodes.Get("1:0.3.1").Value.Range), "Paths inside the tree resolve.");
        Assert.AreEqual(ErrorCodes.NotFound, nodes.Get(id).Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, nodes.Children(id).Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, nodes.Parent(id).Error!.Code);
    }

    [TestMethod]
    [DataRow("c-sharp", "class { void M( }")]
    [DataRow("json", "[1, 2")]
    [DataRow("python", "def f(:\n    return (1 +\n")]
    public async Task Nodes_OfMalformedSource_FlagErrorAndMissingNodesAndStayNavigable(string grammar, string text)
    {
        using var tree = await ParseAsync(grammar, text);
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);

        var all = Walk(nodes);
        var flagged = all.Where(n => n.IsError || n.IsMissing).ToList();

        Assert.IsTrue(all[0].HasError);
        Assert.IsNotEmpty(flagged, tree.Root.ToString());
        foreach (var node in flagged)
        {
            Assert.IsTrue(node.HasError, node.Id);
            if (node.IsError)
            {
                Assert.AreEqual("ERROR", node.Type, node.Id);
            }

            if (node.IsMissing)
            {
                Assert.IsTrue(node.Range.IsEmpty, $"{node.Id}: a missing node covers no text.");
                Assert.AreEqual(0, node.ChildCount, node.Id);
            }

            Assert.AreEqual(node, nodes.Get(node.Id).Value);
            for (var parent = nodes.Parent(node.Id).Value; parent is not null; parent = nodes.Parent(parent.Id).Value)
            {
                Assert.IsTrue(parent.HasError, $"{parent.Id} contains {node.Id}.");
            }
        }

        foreach (var node in all)
        {
            Assert.IsTrue(node.Range.FitsIn(text.Length), node.Id);
        }
    }

    [TestMethod]
    public async Task Nodes_OfAnEmptyDocument_AreJustAnEmptyRoot()
    {
        using var tree = await ParseAsync("python", string.Empty);
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);

        var root = nodes.Root().Value;

        Assert.AreEqual(new SyntaxNodeInfo("1:", "module", IsNamed: true, IsError: false, IsMissing: false, HasError: false, TextRange.Caret(0), ChildCount: 0, FieldName: null), root);
        Assert.IsEmpty(nodes.Children(root.Id).Value.Nodes);
        Assert.AreEqual(root, nodes.Enclosing(0).Value);
        Assert.AreEqual(ErrorCodes.InvalidArgument, nodes.Enclosing(1).Error!.Code);
        Assert.AreEqual(ErrorCodes.NotFound, nodes.Get("1:0").Error!.Code);
    }

    [TestMethod]
    public async Task Operations_AfterTheTreeWasDisposed_ReportAStaleVersionInsteadOfThrowing()
    {
        var tree = await ParseAsync("json", "[1]");
        var nodes = new SyntaxNodes(DocumentVersion.Initial, tree);
        var rootId = nodes.Root().Value.Id;

        tree.Dispose();
        OperationError?[] errors =
        [
            nodes.Root().Error, nodes.Get(rootId).Error, nodes.Children(rootId).Error, nodes.Parent(rootId).Error,
            nodes.Enclosing(0).Error, nodes.Enclosing(TextRange.FromBounds(0, 3)).Error,
        ];

        foreach (var error in errors)
        {
            Assert.AreEqual(ErrorCodes.StaleVersion, error!.Code);
            Assert.AreEqual(SyntaxNodes.TreeDisposed, error.Details!["reason"]);
        }
    }

    private async Task<SyntaxTree> ParseAsync(string grammar, string text) =>
        (await new SyntaxParser(new GrammarStore()).ParseAsync(grammar, TextBuffer.FromText(text).Snapshot, TestContext.CancellationToken)).Value;

    /// <summary>Every node of the tree, parents before children, read only through the projection.</summary>
    private static List<SyntaxNodeInfo> Walk(SyntaxNodes nodes)
    {
        var all = new List<SyntaxNodeInfo> { nodes.Root().Value };
        for (var i = 0; i < all.Count; i++)
        {
            all.AddRange(ChildrenOf(nodes, all[i]));
        }

        return all;
    }

    /// <summary>All children of a node, fetched in small pages.</summary>
    private static List<SyntaxNodeInfo> ChildrenOf(SyntaxNodes nodes, SyntaxNodeInfo node)
    {
        var children = new List<SyntaxNodeInfo>();
        SyntaxNodePage page;
        do
        {
            page = nodes.Children(node.Id, children.Count, 7).Value;
            children.AddRange(page.Nodes);
        }
        while (page.Nodes.Count > 0 && page.HasMore);

        Assert.HasCount(node.ChildCount, children, $"{node.Id}: the pages must add up to the node's child count.");
        return children;
    }

    /// <summary>The node an id's path leads to when followed through the binding's child lists.</summary>
    private static global::TreeSitter.Node NativeNode(SyntaxTree tree, string id)
    {
        var node = tree.Root;
        foreach (var index in PathOf(id).Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node.Children[int.Parse(index, CultureInfo.InvariantCulture)];
        }

        return node;
    }

    private static string PathOf(string id) => id[(id.IndexOf(':') + 1)..];
}
