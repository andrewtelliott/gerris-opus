using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Languages.Lsp;
using Gerris.Languages.Lsp.Features;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp.Features;

/// <summary>
/// G-127: each location request is gated on its own provider and its results are normalized, with external targets
/// flagged. G-128: references forwards <c>includeDeclaration</c>, and results are paged with validated bounds.
/// </summary>
[TestClass]
public sealed class LocationFeatureTests
{
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;
    private const string Range = """{"start":{"line":0,"character":0},"end":{"line":0,"character":1}}""";

    [TestMethod]
    [DataRow(0, "definitionProvider")]
    [DataRow(1, "declarationProvider")]
    [DataRow(2, "implementationProvider")]
    [DataRow(3, "typeDefinitionProvider")]
    [DataRow(4, "referencesProvider")]
    public async Task RequestAsync_ProviderNotAdvertised_ReturnsUnsupportedNamingTheProvider(int kind, string provider)
    {
        await using var session = await FeatureSession.StartAsync("{}");
        var document = FeatureSession.OpenDocument("print");

        var result = await LocationFeature.RequestAsync(session.Client, document, session.FilePath, 0, (LocationKind)kind, session.Root);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("capability_missing", result.Error.Details!["reason"]);
        Assert.AreEqual(provider, result.Error.Details["provider"]);
    }

    [TestMethod]
    public async Task RequestAsync_LocationsInsideAndOutsideWorkspace_FlagsExternalTargets()
    {
        await using var session = await FeatureSession.StartAsync("""{"definitionProvider":true}""");
        var document = FeatureSession.OpenDocument("print");
        string inside = LspFileUri.ToUri(session.FilePath).AbsoluteUri;
        string outside = new Uri(Path.Combine(Path.GetTempPath(), "gerris-outside-probe.cs")).AbsoluteUri;

        var task = LocationFeature.RequestAsync(session.Client, document, session.FilePath, 0, LocationKind.Definition, session.Root);
        var request = await session.Server.ReceiveAsync();
        Assert.AreEqual("textDocument/definition", request.Method);
        await session.Server.RespondAsync(request, $$"""
            [{"uri":"{{inside}}","range":{{Range}}},{"uri":"{{outside}}","range":{{Range}}},{"uri":"https://example.com/x.cs","range":{{Range}}}]
            """);

        var set = (await task.WaitAsync(Patience)).Value;
        var items = set.Page(0, 10).Value;
        Assert.AreEqual(3, items.Count);
        Assert.IsFalse(items[0].IsExternal);
        Assert.IsTrue(items[1].IsExternal);
        Assert.IsTrue(items[2].IsExternal);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RequestAsync_References_ForwardsIncludeDeclaration(bool includeDeclaration)
    {
        await using var session = await FeatureSession.StartAsync("""{"referencesProvider":true}""");
        var document = FeatureSession.OpenDocument("print");

        var task = LocationFeature.RequestAsync(session.Client, document, session.FilePath, 0, LocationKind.References, session.Root, includeDeclaration);
        var request = await session.Server.ReceiveAsync();

        Assert.AreEqual("textDocument/references", request.Method);
        Assert.AreEqual(includeDeclaration, request.Params.GetProperty("context").GetProperty("includeDeclaration").GetBoolean());
        await session.Server.RespondAsync(request, "[]");
        Assert.IsTrue((await task.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task LocationSetPage_SlicesInServerOrderAndRejectsBadBounds()
    {
        await using var session = await FeatureSession.StartAsync("""{"referencesProvider":true}""");
        var document = FeatureSession.OpenDocument("print");
        string uri = LspFileUri.ToUri(session.FilePath).AbsoluteUri;

        var task = LocationFeature.RequestAsync(session.Client, document, session.FilePath, 0, LocationKind.References, session.Root);
        await session.Server.RespondAsync(await session.Server.ReceiveAsync(), $$"""
            [{"uri":"{{uri}}","range":{{Range}}},{"uri":"{{uri}}","range":{{Range}}},{"uri":"{{uri}}","range":{{Range}}}]
            """);
        var set = (await task.WaitAsync(Patience)).Value;

        Assert.AreEqual(2, set.Page(1, 2).Value.Count);
        Assert.AreEqual(0, set.Page(9, 1).Value.Count);
        Assert.AreEqual(ErrorCodes.InvalidArgument, set.Page(-1, 1).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, set.Page(0, 0).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, set.Page(0, LocationSet.MaxPageSize + 1).Error!.Code);
    }

    [TestMethod]
    public void TextDocumentCapabilities_Writer_AdvertisesSupportForEveryFeature()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            LspFeatureCapabilities.WriteTextDocument(writer);
            writer.WriteEndObject();
        }

        var document = JsonDocument.Parse(stream.ToArray()).RootElement;
        Assert.IsTrue(document.GetProperty("completion").GetProperty("completionItem").GetProperty("snippetSupport").GetBoolean());
        Assert.AreEqual(1, document.GetProperty("completion").GetProperty("completionItem").GetProperty("tagSupport").GetProperty("valueSet")[0].GetInt32());
        Assert.AreEqual("markdown", document.GetProperty("hover").GetProperty("contentFormat")[0].GetString());
        Assert.IsTrue(document.GetProperty("signatureHelp").GetProperty("signatureInformation").GetProperty("parameterInformation").GetProperty("labelOffsetSupport").GetBoolean());
        Assert.IsTrue(document.GetProperty("definition").GetProperty("linkSupport").GetBoolean());
        Assert.IsTrue(document.TryGetProperty("references", out _));
    }
}
