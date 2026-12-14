using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Definitions;
using Gerris.Languages.Syntax;
using Gerris.Platform.Native;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>G-100: initial Tree-sitter parse of a document snapshot, off the calling thread, cancellable, with native cleanup.</summary>
[TestClass]
public sealed class SyntaxParserTests
{
    private static readonly LanguageRegistry Languages = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("greeter.cs", "compilation_unit", "using_directive file_scoped_namespace_declaration comment class_declaration enum_declaration")]
    [DataRow("shapes.py", "module", "import_statement class_definition function_definition")]
    [DataRow("settings.json", "document", "object")]
    [DataRow("counter.tsx", "program", "import_statement interface_declaration export_statement")]
    public async Task ParseAsync_Fixture_ProducesExpectedRootAndChildNodeTypes(string fixture, string rootType, string childTypes)
    {
        var parser = new SyntaxParser(new GrammarStore());
        var snapshot = FixtureSnapshot(fixture);

        using var tree = (await parser.ParseAsync(Languages.Detect(fixture).Grammar!, snapshot, TestContext.CancellationToken)).Value;

        var root = tree.Root;
        Assert.AreEqual(rootType, root.Type);
        Assert.AreEqual(childTypes, string.Join(" ", root.NamedChildren.Select(c => c.Type)));
        Assert.IsFalse(root.HasError, root.ToString());
        Assert.AreEqual(0, root.StartIndex);
        Assert.AreEqual(snapshot.Length, root.EndIndex);
    }

    [TestMethod]
    public async Task ParseAsync_CSharpFixture_NodeOffsetsAreSnapshotOffsetsAfterNonBmpText()
    {
        var parser = new SyntaxParser(new GrammarStore());
        var snapshot = FixtureSnapshot("greeter.cs");
        var text = snapshot.GetText();

        using var tree = (await parser.ParseAsync("c-sharp", snapshot, TestContext.CancellationToken)).Value;

        var type = tree.Root.NamedChildren.Single(c => c.Type == "class_declaration");
        var method = type.GetChildForField("body")!.NamedChildren.Single(c => c.Type == "method_declaration");
        var name = method.GetChildForField("name")!;
        Assert.IsGreaterThan(text.IndexOf("😀", StringComparison.Ordinal), type.StartIndex);
        Assert.AreEqual(text.IndexOf("public class", StringComparison.Ordinal), type.StartIndex);
        Assert.AreEqual("Greeter", type.GetChildForField("name")!.Text);
        Assert.AreEqual("Greet", snapshot.GetText(name.StartIndex, name.EndIndex - name.StartIndex));
        Assert.AreEqual("field_declaration method_declaration", string.Join(" ", type.GetChildForField("body")!.NamedChildren.Select(c => c.Type)));
    }

    [TestMethod]
    public async Task ParseAsync_MalformedOrEmptyDocument_StillYieldsATree()
    {
        var parser = new SyntaxParser(new GrammarStore());

        using var malformed = (await parser.ParseAsync("c-sharp", TextBuffer.FromText("class { void M( }").Snapshot, TestContext.CancellationToken)).Value;
        using var empty = (await parser.ParseAsync("python", new TextBuffer().Snapshot, TestContext.CancellationToken)).Value;

        Assert.AreEqual("compilation_unit", malformed.Root.Type);
        Assert.IsTrue(malformed.Root.HasError);
        Assert.AreEqual("module", empty.Root.Type);
        Assert.IsEmpty(empty.Root.Children);
    }

    [TestMethod]
    public async Task Dispose_Tree_DeletesTheNativeTreeAndReleasesTheGrammarWithTheLastTree()
    {
        var store = new GrammarStore();
        var parser = new SyntaxParser(store);
        var first = (await parser.ParseAsync("python", FixtureSnapshot("shapes.py"), TestContext.CancellationToken)).Value;
        var second = (await parser.ParseAsync("python", TextBuffer.FromText("x = 1\n").Snapshot, TestContext.CancellationToken)).Value;
        var nativeTree = first.Root.Tree;

        first.Dispose();
        first.Dispose();

        Assert.IsTrue(first.IsDisposed);
        Assert.ThrowsExactly<ObjectDisposedException>(() => first.Root);
        Assert.ThrowsExactly<ObjectDisposedException>(() => nativeTree.RootNode, "The native tree handle must be deleted.");
        CollectionAssert.AreEqual(new[] { "python" }, store.Loaded.ToList(), "The grammar is still used by the second tree.");
        Assert.AreEqual("module", second.Root.Type);

        second.Dispose();

        Assert.IsEmpty(store.Loaded);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX)]
    [SupportedOSPlatform("macos")]
    public async Task Dispose_LastTree_UnloadsTheGrammarLibraryFromTheProcess()
    {
        using var directory = TempWorkspace.Create();
        var bundled = NativeLibraryLocator.ForApplication.Resolve("tree-sitter-json").Value;
        var library = Path.Combine(directory.Root, Path.GetFileName(bundled));
        File.Copy(bundled, library);
        var parser = new SyntaxParser(new GrammarStore(new NativeLibraryLocator([directory.Root])));

        var tree = (await parser.ParseAsync("json", FixtureSnapshot("settings.json"), TestContext.CancellationToken)).Value;
        var loadedWhileTreeLives = LoadedImages.Contains(library);
        var rootType = tree.Root.Type;
        tree.Dispose();

        Assert.IsTrue(loadedWhileTreeLives);
        Assert.AreEqual("document", rootType);
        Assert.IsFalse(LoadedImages.Contains(library), "The grammar library is still mapped after its only tree was disposed.");
    }

    [TestMethod]
    public async Task ParseAsync_CancelledBeforeStart_ReturnsCancelledWithoutLoadingTheGrammar()
    {
        var store = new GrammarStore();
        var parser = new SyntaxParser(store);

        var result = await parser.ParseAsync("c-sharp", FixtureSnapshot("greeter.cs"), new CancellationToken(canceled: true));

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
        Assert.IsEmpty(store.Loaded);
    }

    [TestMethod]
    public async Task ParseAsync_CancelledWhileParsing_StopsTheNativeParseAndReleasesEverything()
    {
        var store = new GrammarStore();
        var parser = new SyntaxParser(store);
        var snapshot = LargeCSharpDocument(4 * 1024 * 1024);
        using var cancellation = new CancellationTokenSource();

        var parsing = parser.ParseAsync("c-sharp", snapshot, cancellation.Token);
        // The grammar is acquired by the parse itself, so this is the moment the background parse has begun.
        Assert.IsTrue(SpinWait.SpinUntil(() => store.Loaded.Count == 1, TimeSpan.FromSeconds(30)));
        cancellation.Cancel();
        var result = await parsing;

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code, "The parse ran to completion instead of stopping.");
        var stoppedAt = int.Parse(result.Error.Details!["offset"], CultureInfo.InvariantCulture);
        Assert.IsLessThan(snapshot.Length, stoppedAt, "The parser was interrupted before the end of the document.");
        Assert.AreEqual(snapshot.Length.ToString(CultureInfo.InvariantCulture), result.Error.Details["length"]);
        Assert.IsEmpty(store.Loaded, "A cancelled parse must not keep the grammar loaded.");
    }

    [TestMethod]
    public void ParseAsync_FromAThreadWithASynchronizationContext_RunsElsewhereAndNeverPostsBack()
    {
        var parser = new SyntaxParser(new GrammarStore());
        var snapshot = LargeCSharpDocument(512 * 1024);
        var context = new CountingSynchronizationContext();
        var completedSynchronously = true;
        OperationResult<SyntaxTree> result = default;

        // Stands in for the UI thread: it starts the parse, stays free, then blocks on the result (which would deadlock
        // or post if any part of the parse needed this thread).
        var uiThread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var parsing = parser.ParseAsync("c-sharp", snapshot, TestContext.CancellationToken);
            completedSynchronously = parsing.IsCompleted;
            result = parsing.GetAwaiter().GetResult();
        });
        uiThread.Start();
        Assert.IsTrue(uiThread.Join(TimeSpan.FromSeconds(60)), "Blocking on the parse from the starting thread deadlocked.");

        using var tree = result.Value;
        Assert.IsFalse(completedSynchronously, "ParseAsync parsed on the calling thread.");
        Assert.AreEqual(0, context.Posts);
        Assert.AreEqual("compilation_unit", tree.Root.Type);
    }

    [TestMethod]
    public async Task ParseAsync_ManyDocumentsConcurrently_EachGetsItsOwnTreeAndEverythingIsReleased()
    {
        var store = new GrammarStore();
        var parser = new SyntaxParser(store);
        string[] fixtures = ["greeter.cs", "shapes.py", "settings.json", "counter.tsx"];

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(i =>
        {
            var fixture = fixtures[i % fixtures.Length];
            return parser.ParseAsync(Languages.Detect(fixture).Grammar!, FixtureSnapshot(fixture), TestContext.CancellationToken);
        }));

        CollectionAssert.AreEqual(new[] { "c-sharp", "json", "python", "tsx" }, store.Loaded.ToList());
        for (var i = 0; i < results.Length; i++)
        {
            using var tree = results[i].Value;
            Assert.IsFalse(tree.Root.HasError);
            Assert.AreEqual(Languages.Detect(fixtures[i % fixtures.Length]).Grammar, tree.GrammarId);
        }

        Assert.IsEmpty(store.Loaded);
    }

    [TestMethod]
    public async Task ParseAsync_UnavailableGrammarOrOversizedDocument_ReportsATypedError()
    {
        var store = new GrammarStore();
        var snapshot = FixtureSnapshot("shapes.py");

        var unavailable = await new SyntaxParser(store).ParseAsync("verilog", snapshot, TestContext.CancellationToken);
        var tooLong = await new SyntaxParser(store, maxLength: snapshot.Length - 1).ParseAsync("python", snapshot, TestContext.CancellationToken);
        using var atTheLimit = (await new SyntaxParser(store, maxLength: snapshot.Length).ParseAsync("python", snapshot, TestContext.CancellationToken)).Value;

        Assert.AreEqual(ErrorCodes.ProviderUnavailable, unavailable.Error!.Code);
        Assert.AreEqual(GrammarStore.GrammarUnavailable, unavailable.Error.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.LimitExceeded, tooLong.Error!.Code);
        Assert.AreEqual("module", atTheLimit.Root.Type);
    }

    /// <summary>The fixture as a document snapshot made of several pieces, as an edited buffer would be.</summary>
    private static TextSnapshot FixtureSnapshot(string fixture)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Syntax", "Fixtures", fixture));
        var buffer = new TextBuffer();
        for (var end = text.Length; end > 0;)
        {
            var start = Math.Max(0, end - 97);
            if (start > 0 && char.IsLowSurrogate(text[start]))
            {
                start--;
            }

            buffer.Insert(0, text.AsSpan(start, end - start));
            end = start;
        }

        Assert.IsGreaterThan(1, buffer.PieceCount);
        Assert.AreEqual(text, buffer.Snapshot.GetText());
        return buffer.Snapshot;
    }

    private static TextSnapshot LargeCSharpDocument(int minimumLength)
    {
        var text = new StringBuilder("namespace Generated;\n\npublic static class Numbers\n{\n", minimumLength + 256);
        for (var i = 0; text.Length < minimumLength; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"    public static int Add{i}(int left, int right) => (left + right) * {i} - Scale(left, {i});\n");
        }

        text.Append("    private static int Scale(int value, int factor) => value * factor;\n}\n");
        return TextBuffer.FromText(text.ToString()).Snapshot;
    }

    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);

        public override void Send(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);
    }
}
