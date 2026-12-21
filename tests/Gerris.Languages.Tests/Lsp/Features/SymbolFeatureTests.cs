using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp;
using Gerris.Languages.Lsp.Features;
using Gerris.Languages.Lsp.Results;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp.Features;

/// <summary>
/// G-129: document symbols and workspace symbol search are gated on their providers, flat and hierarchical forms are
/// flattened in order, external locations are flagged, stale and cancelled responses are not returned, and results
/// are paged with validated bounds.
/// </summary>
[TestClass]
public sealed class SymbolFeatureTests
{
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;
    private const string Range = """{"start":{"line":0,"character":0},"end":{"line":0,"character":1}}""";

    [TestMethod]
    public async Task DocumentSymbolsAsync_ProviderNotAdvertised_ReturnsUnsupportedNamingTheProvider()
    {
        await using var session = await FeatureSession.StartAsync("{}");
        var document = FeatureSession.OpenDocument("print");

        var result = await SymbolFeature.DocumentSymbolsAsync(session.Client, document, session.FilePath, session.Root);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("documentSymbolProvider", result.Error.Details!["provider"]);
    }

    [TestMethod]
    public async Task WorkspaceSymbolsAsync_ProviderNotAdvertised_ReturnsUnsupportedNamingTheProvider()
    {
        await using var session = await FeatureSession.StartAsync("{}");

        var result = await SymbolFeature.WorkspaceSymbolsAsync(session.Client, session.Root, "Foo");

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("workspaceSymbolProvider", result.Error.Details!["provider"]);
    }

    [TestMethod]
    public async Task DocumentSymbolsAsync_HierarchicalSymbols_FlattenedDepthFirstWithDepth()
    {
        await using var session = await FeatureSession.StartAsync("""{"documentSymbolProvider":true}""");
        var document = FeatureSession.OpenDocument("class Outer { int Inner; } int Second;");

        var task = SymbolFeature.DocumentSymbolsAsync(session.Client, document, session.FilePath, session.Root);
        var request = await session.Server.ReceiveAsync();
        Assert.AreEqual("textDocument/documentSymbol", request.Method);
        await session.Server.RespondAsync(request, $$"""
            [{"name":"Outer","kind":5,"range":{{Range}},"selectionRange":{{Range}},
              "children":[{"name":"Inner","kind":8,"range":{{Range}},"selectionRange":{{Range}}}]},
             {"name":"Second","kind":13,"range":{{Range}},"selectionRange":{{Range}}}]
            """);

        var items = (await task.WaitAsync(Patience)).Value.Page(0, 10).Value;

        CollectionAssert.AreEqual(new[] { "Outer", "Inner", "Second" }, items.Select(item => item.Name).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 0 }, items.Select(item => item.Depth).ToArray());
        Assert.IsTrue(items.All(item => item.Range is not null && item.SelectionRange is not null && !item.IsExternal));
    }

    [TestMethod]
    public async Task DocumentSymbolsAsync_RequestCarriesTextDocumentWithoutPosition()
    {
        await using var session = await FeatureSession.StartAsync("""{"documentSymbolProvider":true}""");
        var document = FeatureSession.OpenDocument("print");

        var task = SymbolFeature.DocumentSymbolsAsync(session.Client, document, session.FilePath, session.Root);
        var request = await session.Server.ReceiveAsync();
        await session.Server.RespondAsync(request, "[]");
        await task.WaitAsync(Patience);

        Assert.IsTrue(request.Params.TryGetProperty("textDocument", out var textDocument));
        Assert.AreEqual(LspFileUri.ToUri(session.FilePath).AbsoluteUri, textDocument.GetProperty("uri").GetString());
        Assert.IsFalse(request.Params.TryGetProperty("position", out _));
    }

    [TestMethod]
    public async Task DocumentSymbolsAsync_FlatSymbolInformation_FlagsExternalLocations()
    {
        await using var session = await FeatureSession.StartAsync("""{"documentSymbolProvider":true}""");
        var document = FeatureSession.OpenDocument("print");
        string inside = LspFileUri.ToUri(session.FilePath).AbsoluteUri;
        string outside = new Uri(Path.Combine(Path.GetTempPath(), "gerris-outside-symbol.cs")).AbsoluteUri;

        var task = SymbolFeature.DocumentSymbolsAsync(session.Client, document, session.FilePath, session.Root);
        var request = await session.Server.ReceiveAsync();
        await session.Server.RespondAsync(request, """
            [{"name":"A","kind":12,"location":{"uri":"INSIDE","range":RANGE}},
             {"name":"B","kind":12,"location":{"uri":"OUTSIDE"}},
             {"name":"C","kind":12,"location":{"uri":"https://example.com/c.cs"}}]
            """.Replace("INSIDE", inside).Replace("OUTSIDE", outside).Replace("RANGE", Range));

        var items = (await task.WaitAsync(Patience)).Value.Page(0, 10).Value;

        Assert.AreEqual(3, items.Count);
        Assert.IsNotNull(items[0].Range);
        Assert.IsNull(items[1].Range);
        Assert.IsFalse(items[0].IsExternal);
        Assert.IsTrue(items[1].IsExternal);
        Assert.IsTrue(items[2].IsExternal);
    }

    [TestMethod]
    public async Task DocumentSymbolsAsync_DocumentChangedBeforeResponse_ReturnsStaleVersion()
    {
        await using var session = await FeatureSession.StartAsync("""{"documentSymbolProvider":true}""");
        var document = FeatureSession.OpenDocument("print");

        var task = SymbolFeature.DocumentSymbolsAsync(session.Client, document, session.FilePath, session.Root);
        var request = await session.Server.ReceiveAsync();
        document.ApplyEdits(document.Version, [new TextEdit(TextRange.Caret(0), "x")]);
        await session.Server.RespondAsync(request, "[]");

        Assert.AreEqual(ErrorCodes.StaleVersion, (await task.WaitAsync(Patience)).Error!.Code);
    }

    [TestMethod]
    public async Task DocumentSymbolsAsync_CancelledWhileWaiting_ReturnsCancelled()
    {
        await using var session = await FeatureSession.StartAsync("""{"documentSymbolProvider":true}""");
        var document = FeatureSession.OpenDocument("print");
        using var cancellation = new CancellationTokenSource();

        var task = SymbolFeature.DocumentSymbolsAsync(session.Client, document, session.FilePath, session.Root, cancellation.Token);
        await session.Server.ReceiveAsync();
        cancellation.Cancel();

        Assert.AreEqual(ErrorCodes.Cancelled, (await task.WaitAsync(Patience)).Error!.Code);
    }

    [TestMethod]
    public async Task WorkspaceSymbolsAsync_QuerySentAndLocationsFlagged()
    {
        await using var session = await FeatureSession.StartAsync("""{"workspaceSymbolProvider":true}""");
        string inside = LspFileUri.ToUri(session.FilePath).AbsoluteUri;
        string outside = new Uri(Path.Combine(Path.GetTempPath(), "gerris-outside-workspace.cs")).AbsoluteUri;

        var task = SymbolFeature.WorkspaceSymbolsAsync(session.Client, session.Root, "Foo");
        var request = await session.Server.ReceiveAsync();
        Assert.AreEqual("workspace/symbol", request.Method);
        Assert.AreEqual("Foo", request.Params.GetProperty("query").GetString());
        await session.Server.RespondAsync(request, """
            [{"name":"Foo","kind":5,"location":{"uri":"INSIDE","range":RANGE}},
             {"name":"Bar","kind":5,"location":{"uri":"OUTSIDE"}},
             {"name":"Baz","kind":5,"location":{"uri":"https://example.com/baz.cs"}}]
            """.Replace("INSIDE", inside).Replace("OUTSIDE", outside).Replace("RANGE", Range));

        var items = (await task.WaitAsync(Patience)).Value.Page(0, 10).Value;

        Assert.AreEqual(3, items.Count);
        Assert.IsFalse(items[0].IsExternal);
        Assert.IsTrue(items[1].IsExternal);
        Assert.IsTrue(items[2].IsExternal);
    }

    [TestMethod]
    public async Task WorkspaceSymbolsAsync_EntryWithoutLocation_IsFlaggedExternal()
    {
        await using var session = await FeatureSession.StartAsync("""{"workspaceSymbolProvider":true}""");

        var task = SymbolFeature.WorkspaceSymbolsAsync(session.Client, session.Root, "Foo");
        var request = await session.Server.ReceiveAsync();
        await session.Server.RespondAsync(request, $$"""[{"name":"Foo","kind":5,"range":{{Range}},"selectionRange":{{Range}}}]""");

        var items = (await task.WaitAsync(Patience)).Value.Page(0, 10).Value;

        Assert.AreEqual(1, items.Count);
        Assert.IsNull(items[0].Document);
        Assert.IsTrue(items[0].IsExternal);
    }

    [TestMethod]
    public async Task WorkspaceSymbolsAsync_QueryTooLong_ReturnsInvalidArgumentWithReason()
    {
        await using var session = await FeatureSession.StartAsync("""{"workspaceSymbolProvider":true}""");
        string query = new('a', SymbolFeature.MaxQueryLength + 1);

        var result = await SymbolFeature.WorkspaceSymbolsAsync(session.Client, session.Root, query);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual("query_too_long", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task WorkspaceSymbolsAsync_CancelledWhileWaiting_ReturnsCancelled()
    {
        await using var session = await FeatureSession.StartAsync("""{"workspaceSymbolProvider":true}""");
        using var cancellation = new CancellationTokenSource();

        var task = SymbolFeature.WorkspaceSymbolsAsync(session.Client, session.Root, "Foo", cancellation.Token);
        await session.Server.ReceiveAsync();
        cancellation.Cancel();

        Assert.AreEqual(ErrorCodes.Cancelled, (await task.WaitAsync(Patience)).Error!.Code);
    }

    [TestMethod]
    public void Page_ValidRange_ReturnsSliceInOrderAndEmptyPastTheEnd()
    {
        var set = Set(3);

        CollectionAssert.AreEqual(new[] { "s1" }, set.Page(1, 1).Value.Select(item => item.Name).ToArray());
        Assert.AreEqual(0, set.Page(10, 5).Value.Count);
    }

    [TestMethod]
    [DataRow(-1, 1)]
    [DataRow(0, 0)]
    [DataRow(0, 501)]
    public void Page_InvalidBounds_ReturnsInvalidArgument(int offset, int count)
    {
        var result = Set(3).Page(offset, count);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.AreEqual("invalid_page", result.Error.Details!["reason"]);
    }

    private static SymbolSet Set(int count)
    {
        var items = Enumerable.Range(0, count)
            .Select(i => new SymbolEntry($"s{i}", 12, null, null, null, null, 0, false))
            .ToList();
        return new SymbolSet(items, 0);
    }
}
