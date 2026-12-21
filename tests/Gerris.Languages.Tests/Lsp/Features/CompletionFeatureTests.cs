using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Features;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp.Features;

/// <summary>
/// G-119: completion requests are gated on the provider, send the trigger kind and character, keep incomplete lists
/// for a re-request, discard stale results, and resolve items only when the server advertises it.
/// </summary>
[TestClass]
public sealed class CompletionFeatureTests
{
    private const string Advertised = """{"completionProvider":{"resolveProvider":true,"triggerCharacters":["."]}}""";
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;

    [TestMethod]
    public async Task RequestAsync_ProviderNotAdvertised_ReturnsUnsupported()
    {
        await using var session = await FeatureSession.StartAsync("{}");
        var document = FeatureSession.OpenDocument("pr");

        var result = await CompletionFeature.RequestAsync(session.Client, document, session.FilePath, 2, CompletionTriggerKind.Invoked, null);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("capability_missing", result.Error.Details!["reason"]);
        Assert.AreEqual("completionProvider", result.Error.Details["provider"]);
    }

    [TestMethod]
    public async Task RequestAsync_InvokedKind_SendsTriggerKindOneWithoutCharacter()
    {
        await using var session = await FeatureSession.StartAsync(Advertised);
        var document = FeatureSession.OpenDocument("pr");

        var task = CompletionFeature.RequestAsync(session.Client, document, session.FilePath, 2, CompletionTriggerKind.Invoked, null);
        var request = await session.Server.ReceiveAsync();

        Assert.AreEqual("textDocument/completion", request.Method);
        var context = request.Params.GetProperty("context");
        Assert.AreEqual(1, context.GetProperty("triggerKind").GetInt32());
        Assert.IsFalse(context.TryGetProperty("triggerCharacter", out _));
        Assert.AreEqual(2, request.Params.GetProperty("position").GetProperty("character").GetInt32());
        await session.Server.RespondAsync(request, "[]");
        Assert.IsTrue((await task.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task RequestAsync_TriggerCharacterKind_SendsKindTwoAndCharacter()
    {
        await using var session = await FeatureSession.StartAsync(Advertised);
        var document = FeatureSession.OpenDocument("a.");

        var task = CompletionFeature.RequestAsync(session.Client, document, session.FilePath, 2, CompletionTriggerKind.TriggerCharacter, '.');
        var request = await session.Server.ReceiveAsync();

        var context = request.Params.GetProperty("context");
        Assert.AreEqual(2, context.GetProperty("triggerKind").GetInt32());
        Assert.AreEqual(".", context.GetProperty("triggerCharacter").GetString());
        await session.Server.RespondAsync(request, "[]");
        Assert.IsTrue((await task.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task RequestAsync_TriggerCharacterKindWithoutCharacter_ReturnsInvalidArgument()
    {
        await using var session = await FeatureSession.StartAsync(Advertised);
        var document = FeatureSession.OpenDocument("a.");

        var result = await CompletionFeature.RequestAsync(session.Client, document, session.FilePath, 2, CompletionTriggerKind.TriggerCharacter, null);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public async Task RequestAsync_IncompleteList_IsReturnedAndRerequestSendsKindThree()
    {
        await using var session = await FeatureSession.StartAsync(Advertised);
        var document = FeatureSession.OpenDocument("pr");

        var first = CompletionFeature.RequestAsync(session.Client, document, session.FilePath, 2, CompletionTriggerKind.Invoked, null);
        var firstRequest = await session.Server.ReceiveAsync();
        await session.Server.RespondAsync(firstRequest, """{"isIncomplete":true,"items":[{"label":"print"}]}""");
        var outcome = (await first.WaitAsync(Patience)).Value;
        Assert.IsTrue(outcome.Result.IsIncomplete);
        Assert.AreEqual("print", outcome.Result.Items[0].Label);

        var again = CompletionFeature.RequestAsync(session.Client, document, session.FilePath, 2, CompletionTriggerKind.TriggerForIncomplete, null);
        var secondRequest = await session.Server.ReceiveAsync();
        Assert.AreEqual(3, secondRequest.Params.GetProperty("context").GetProperty("triggerKind").GetInt32());
        await session.Server.RespondAsync(secondRequest, "[]");
        Assert.IsTrue((await again.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task RequestAsync_DocumentChangedBeforeResponse_ReturnsStaleVersion()
    {
        await using var session = await FeatureSession.StartAsync(Advertised);
        var document = FeatureSession.OpenDocument("pr");

        var task = CompletionFeature.RequestAsync(session.Client, document, session.FilePath, 2, CompletionTriggerKind.Invoked, null);
        var request = await session.Server.ReceiveAsync();
        document.ApplyEdits(document.Version, [new TextEdit(TextRange.Caret(0), "x")]);
        await session.Server.RespondAsync(request, """[{"label":"print"}]""");

        var result = await task.WaitAsync(Patience);
        Assert.AreEqual(ErrorCodes.StaleVersion, result.Error!.Code);
    }

    [TestMethod]
    public async Task RequestAsync_CancelledWhileWaiting_ReturnsCancelled()
    {
        await using var session = await FeatureSession.StartAsync(Advertised);
        var document = FeatureSession.OpenDocument("pr");
        using var cancellation = new CancellationTokenSource();

        var task = CompletionFeature.RequestAsync(session.Client, document, session.FilePath, 2, CompletionTriggerKind.Invoked, null, cancellation.Token);
        await session.Server.ReceiveAsync();
        await cancellation.CancelAsync();

        Assert.AreEqual(ErrorCodes.Cancelled, (await task.WaitAsync(Patience)).Error!.Code);
    }

    [TestMethod]
    public async Task ResolveAsync_ResolveNotAdvertised_ReturnsUnsupportedWithoutSending()
    {
        await using var session = await FeatureSession.StartAsync("""{"completionProvider":{}}""");
        var item = FeatureSession.Item("""{"label":"print"}""");

        var result = await CompletionFeature.ResolveAsync(session.Client, item);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        Assert.AreEqual("resolve_not_advertised", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task ResolveAsync_ResolveAdvertised_SendsRawItemAndNormalizesResponse()
    {
        await using var session = await FeatureSession.StartAsync(Advertised);
        var item = FeatureSession.Item("""{"label":"print","data":42}""");

        var task = CompletionFeature.ResolveAsync(session.Client, item);
        var request = await session.Server.ReceiveAsync();

        Assert.AreEqual("completionItem/resolve", request.Method);
        Assert.AreEqual(42, request.Params.GetProperty("data").GetInt32());
        await session.Server.RespondAsync(request, """{"label":"print","detail":"void print()"}""");
        Assert.AreEqual("void print()", (await task.WaitAsync(Patience)).Value.Detail);
    }
}
