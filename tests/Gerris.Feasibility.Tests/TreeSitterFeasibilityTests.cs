using System.Runtime.InteropServices;
using TreeSitter;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Gerris.Feasibility.Tests;

/// <summary>G-006: TreeSitter.DotNet 1.3.0 native binding, grammar loading, parse and incremental edit.</summary>
[TestClass]
public sealed class TreeSitterFeasibilityTests
{
    // Grammar library names shipped in the package that map to V1 languages.
    public static IEnumerable<object[]> V1Grammars =>
    [
        ["c-sharp"], ["razor"], ["html"], ["css"], ["javascript"], ["typescript"], ["tsx"], ["json"],
        ["python"], ["bash"], ["embedded-template"], ["jsdoc"],
    ];

    [TestMethod]
    public void Parse_CSharp_ProducesExpectedRootAndChildNodeTypes()
    {
        using var language = new Language("c-sharp");
        using var parser = new Parser(language);
        using var tree = parser.Parse("class C { void M() { int x = 1; } }")!;

        var root = tree.RootNode;
        Assert.AreEqual("compilation_unit", root.Type);
        Assert.AreEqual("class_declaration", root.NamedChildren.First().Type);
        Assert.IsFalse(root.HasError);
    }

    [TestMethod]
    public void IncrementalEdit_CSharp_MatchesFreshParseAndReportsChangedRange()
    {
        const string before = "class C\n{\n    void M() { int x = 1; }\n}\n";
        const string inserted = "int y = 2; ";
        var insertAt = before.IndexOf("int x", StringComparison.Ordinal);
        var after = before.Insert(insertAt, inserted);

        using var language = new Language("c-sharp");
        using var parser = new Parser(language);
        using var oldTree = parser.Parse(before)!;
        oldTree.Edit(new Edit
        {
            StartIndex = insertAt,
            OldEndIndex = insertAt,
            NewEndIndex = insertAt + inserted.Length,
            StartPosition = new Point(2, 15),
            OldEndPosition = new Point(2, 15),
            NewEndPosition = new Point(2, 15 + inserted.Length),
        });
        using var incremental = parser.Parse(after, oldTree)!;
        using var fresh = parser.Parse(after)!;

        Assert.AreEqual(fresh.RootNode.ToString(), incremental.RootNode.ToString());
        Assert.IsNotEmpty(oldTree.GetChangedRanges(incremental).ToList());
        Assert.AreEqual(2, incremental.RootNode.Descendants("local_declaration_statement").Count());
    }

    [TestMethod]
    public void Parse_RazorWithEmbeddedCSharpAndHtml_ProducesRazorNodes()
    {
        using var language = new Language("razor");
        using var parser = new Parser(language);
        using var tree = parser.Parse("@page\n<h1>@Model.Title</h1>\n@code {\n    int count;\n}\n")!;

        var types = tree.RootNode.Descendants().Select(n => n.Type).ToHashSet();
        Assert.AreEqual("compilation_unit", tree.RootNode.Type);
        Assert.IsTrue(types.Any(t => t.StartsWith("razor_", StringComparison.Ordinal)), string.Join(",", types));
    }

    [TestMethod]
    public void Query_JavaScriptFunctions_ReturnsCapturesInOrder()
    {
        using var language = new Language("javascript");
        using var parser = new Parser(language);
        using var tree = parser.Parse("function one() { function two() {} }")!;
        using var query = new Query(language, "(function_declaration name: (identifier) @fn)");

        var names = query.Execute(tree.RootNode).Captures.Select(c => c.Node.Text).ToList();

        CollectionAssert.AreEqual(new[] { "one", "two" }, names);
    }

    [TestMethod]
    public void Indices_AfterNonBmpCharacter_AreUtf16CodeUnits()
    {
        using var language = new Language("javascript");
        using var parser = new Parser(language);
        const string source = "var s = \"😀\"; var t = 1;";
        using var tree = parser.Parse(source)!;

        var second = tree.RootNode.NamedChildren.ElementAt(1);
        Assert.AreEqual(source.IndexOf("var t", StringComparison.Ordinal), second.StartIndex);
    }

    [TestMethod]
    [DynamicData(nameof(V1Grammars))]
    public void Language_EachV1Grammar_LoadsAndParsesEmptyInput(string grammar)
    {
        using var language = new Language(grammar);
        using var parser = new Parser(language);
        using var tree = parser.Parse(string.Empty)!;

        Assert.IsNotNull(tree.RootNode.Type);
    }

    [TestMethod]
    public void NativeLibraries_ForCurrentProcess_MatchProcessArchitecture()
    {
        var rid = RuntimeInformation.RuntimeIdentifier;
        var nativeDirectory = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native");
        Assert.IsTrue(Directory.Exists(nativeDirectory), $"Missing {nativeDirectory}");
        var library = Directory.GetFiles(nativeDirectory).Single(p => Path.GetFileNameWithoutExtension(p) is "libtree-sitter" or "tree-sitter");

        var header = new byte[8];
        using (var stream = File.OpenRead(library))
        {
            stream.ReadExactly(header);
        }

        if (OperatingSystem.IsMacOS())
        {
            Assert.AreEqual(0xFEEDFACFu, BitConverter.ToUInt32(header, 0), "Not a 64-bit Mach-O image");
            var cpu = BitConverter.ToUInt32(header, 4);
            var expected = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x0100000Cu : 0x01000007u;
            Assert.AreEqual(expected, cpu, $"Mach-O CPU type 0x{cpu:X8} does not match {RuntimeInformation.ProcessArchitecture}");
        }
        else if (OperatingSystem.IsWindows())
        {
            Assert.AreEqual((byte)'M', header[0]);
            Assert.AreEqual((byte)'Z', header[1]);
        }
    }
}

internal static class NodeExtensions
{
    public static IEnumerable<Node> Descendants(this Node node, string? type = null)
    {
        foreach (var child in node.Children)
        {
            if (type is null || child.Type == type)
            {
                yield return child;
            }

            foreach (var descendant in child.Descendants(type))
            {
                yield return descendant;
            }
        }
    }
}
