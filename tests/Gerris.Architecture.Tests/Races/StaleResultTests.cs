using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Languages.Lsp;
using Gerris.Languages.Tests.Lsp;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests.Races;

/// <summary>
/// G-292: a provider's late reply to a request the client has already given up on must never answer a newer request.
/// </summary>
[TestClass]
public sealed class StaleResultTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Request_LateReplyToCancelledRequest_IsIgnoredAndNewerRequestGetsItsOwnResult()
    {
        var (endpoint, server) = InMemoryTransport.CreatePair();
        await using var connection = new JsonRpcConnection(
            endpoint.Input,
            endpoint.Output,
            _ => { },
            new Dictionary<string, Func<JsonElement, OperationResult<JsonElement>>>(),
            _ => { });
        connection.Start();
        var provider = new FakeLanguageServer(server);
        using var cancellation = new CancellationTokenSource();

        var first = connection.RequestAsync("textDocument/hover", cancellationToken: cancellation.Token);
        var staleRequest = await provider.ReceiveAsync().WaitAsync(Patience);
                cancellation.Cancel();
        var cancelled = await first.WaitAsync(Patience);
        Assert.IsFalse(cancelled.IsSuccess, "the cancelled request reported success");

        // Cancelling sends $/cancelRequest ahead of anything else; the provider reads it before the next request.
        var cancelNotice = await provider.ReceiveAsync().WaitAsync(Patience);
        Assert.AreEqual("$/cancelRequest", cancelNotice.Method, "the client did not tell the provider about the cancellation");

        var second = connection.RequestAsync("textDocument/hover");
        var freshRequest = await provider.ReceiveAsync().WaitAsync(Patience);
        await provider.RespondAsync(staleRequest, "\"stale\"");
        await provider.RespondAsync(freshRequest, "\"fresh\"");

        var result = await second.WaitAsync(Patience);
        Assert.IsTrue(result.IsSuccess, "the newer request failed");
        Assert.AreEqual("\"fresh\"", result.Value.GetRawText());
    }
}
