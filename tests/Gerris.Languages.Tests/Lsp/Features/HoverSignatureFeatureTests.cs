using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Features;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp.Features;

/// <summary>
/// G-122: hover is gated on <c>hoverProvider</c>, its markup is normalized, and a result for a changed document is
/// discarded. G-123: signature help keeps the active signature and parameter, is gated on <c>signatureHelpProvider</c>,
/// and rejects a missing trigger character.
/// </summary>
[TestClass]
public sealed class HoverSignatureFeatureTests
{
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;

    [TestMethod]
    public async Task HoverRequestAsync_ProviderNotAdvertised_ReturnsUnsupported()
    {
        await using var session = await FeatureSession.StartAsync("{}");
        var document = FeatureSession.OpenDocument("print");

        var result = await HoverFeature.RequestAsync(session.Client, document, session.FilePath, 0);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("hoverProvider", result.Error.Details!["provider"]);
    }

    [TestMethod]
    public async Task HoverRequestAsync_MarkdownContents_IsNormalized()
    {
        await using var session = await FeatureSession.StartAsync("""{"hoverProvider":true}""");
        var document = FeatureSession.OpenDocument("print");

        var task = HoverFeature.RequestAsync(session.Client, document, session.FilePath, 2);
        var request = await session.Server.ReceiveAsync();
        Assert.AreEqual("textDocument/hover", request.Method);
        Assert.AreEqual(2, request.Params.GetProperty("position").GetProperty("character").GetInt32());
        await session.Server.RespondAsync(request, """{"contents":{"kind":"markdown","value":"**print**"}}""");

        var hover = (await task.WaitAsync(Patience)).Value!;
        Assert.IsTrue(hover.Contents.IsMarkdown);
        Assert.AreEqual("**print**", hover.Contents.Text);
    }

    [TestMethod]
    public async Task HoverRequestAsync_DocumentChangedBeforeResponse_ReturnsStaleVersion()
    {
        await using var session = await FeatureSession.StartAsync("""{"hoverProvider":true}""");
        var document = FeatureSession.OpenDocument("print");

        var task = HoverFeature.RequestAsync(session.Client, document, session.FilePath, 2);
        var request = await session.Server.ReceiveAsync();
        document.ApplyEdits(document.Version, [new TextEdit(TextRange.Caret(0), "x")]);
        await session.Server.RespondAsync(request, """{"contents":"late"}""");

        Assert.AreEqual(ErrorCodes.StaleVersion, (await task.WaitAsync(Patience)).Error!.Code);
    }

    [TestMethod]
    public async Task SignatureHelpRequestAsync_ProviderNotAdvertised_ReturnsUnsupported()
    {
        await using var session = await FeatureSession.StartAsync("{}");
        var document = FeatureSession.OpenDocument("f(");

        var result = await SignatureHelpFeature.RequestAsync(session.Client, document, session.FilePath, 2, SignatureTriggerKind.Invoked, null);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("signatureHelpProvider", result.Error.Details!["provider"]);
    }

    [TestMethod]
    public async Task SignatureHelpRequestAsync_TriggerCharacterKindWithoutCharacter_ReturnsInvalidArgument()
    {
        await using var session = await FeatureSession.StartAsync("""{"signatureHelpProvider":{}}""");
        var document = FeatureSession.OpenDocument("f(");

        var result = await SignatureHelpFeature.RequestAsync(session.Client, document, session.FilePath, 2, SignatureTriggerKind.TriggerCharacter, null);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public async Task SignatureHelpRequestAsync_TriggerCharacter_SendsContextAndKeepsActiveIndexes()
    {
        await using var session = await FeatureSession.StartAsync("""{"signatureHelpProvider":{}}""");
        var document = FeatureSession.OpenDocument("f(a, ");

        var task = SignatureHelpFeature.RequestAsync(session.Client, document, session.FilePath, 5, SignatureTriggerKind.TriggerCharacter, ',');
        var request = await session.Server.ReceiveAsync();

        var context = request.Params.GetProperty("context");
        Assert.AreEqual(2, context.GetProperty("triggerKind").GetInt32());
        Assert.AreEqual(",", context.GetProperty("triggerCharacter").GetString());
        Assert.IsFalse(context.GetProperty("isRetrigger").GetBoolean());
        await session.Server.RespondAsync(request, """
            {"signatures":[{"label":"f(a, b)","parameters":[{"label":"a"},{"label":"b"}]},{"label":"g()"}],
             "activeSignature":0,"activeParameter":1}
            """);

        var help = (await task.WaitAsync(Patience)).Value!;
        Assert.AreEqual(0, help.ActiveSignature);
        Assert.AreEqual(1, help.ActiveParameter);
        Assert.AreEqual(2, help.Signatures.Count);
    }
}
