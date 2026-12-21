using System.Globalization;
using System.Text.Json;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp;

/// <summary>
/// A scripted language-server peer for JSON-RPC tests, on the server end of an <see cref="InMemoryTransport"/> pair.
/// The test drives it explicitly: it receives what the client sent and writes exactly the frames the test chooses,
/// so ordering, timing and malformed input are under the test's control. Server-initiated request ids start at 100.
/// Every wait is bounded by <see cref="Patience"/>.
/// </summary>
internal sealed class FakeLanguageServer
{
    /// <summary>Largest wait for any frame; a timeout here means the test expected something that never arrived.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TransportEndpoint _endpoint;
    private long _nextServerRequestId = 100;

    public FakeLanguageServer(TransportEndpoint server)
    {
        _endpoint = server;
    }

    /// <summary>Reads the next frame the client sent. Fails the test if none arrives within <see cref="Patience"/>.</summary>
    public async Task<ReceivedMessage> ReceiveAsync()
    {
        using var cancellation = new CancellationTokenSource(Patience);
        var frame = await ContentLengthFraming.ReadFrameAsync(_endpoint.Input, cancellation.Token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The client closed its output before sending the expected message.");
        using var document = JsonDocument.Parse(frame);
        var root = document.RootElement;
        return new ReceivedMessage(
            frame,
            root.TryGetProperty("method", out var method) ? method.GetString() : null,
            root.TryGetProperty("id", out var id) ? id.Clone() : default,
            root.TryGetProperty("params", out var parameters) ? parameters.Clone() : default,
            root.TryGetProperty("result", out var result) ? result.Clone() : default,
            root.TryGetProperty("error", out var error) ? error.Clone() : default);
    }

    /// <summary>Answers a client request with a success response whose result is <paramref name="resultJson"/>.</summary>
    public Task RespondAsync(ReceivedMessage request, string resultJson) =>
        SendRawAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{request.Id.GetRawText()},\"result\":{resultJson}}}");

    /// <summary>Answers a client request with a JSON-RPC error.</summary>
    public Task RespondErrorAsync(ReceivedMessage request, int code, string message) =>
        SendRawAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{request.Id.GetRawText()},\"error\":{{\"code\":{code.ToString(CultureInfo.InvariantCulture)},\"message\":\"{message}\"}}}}");

    /// <summary>Sends a notification with <paramref name="parametersJson"/> as its params (omitted when null).</summary>
    public Task NotifyAsync(string method, string? parametersJson = null) =>
        SendRawAsync(parametersJson is null
            ? $"{{\"jsonrpc\":\"2.0\",\"method\":\"{method}\"}}"
            : $"{{\"jsonrpc\":\"2.0\",\"method\":\"{method}\",\"params\":{parametersJson}}}");

    /// <summary>Sends a server-initiated request and returns its numeric id, for matching the client's response.</summary>
    public async Task<long> RequestAsync(string method, string? parametersJson = null)
    {
        var id = Interlocked.Increment(ref _nextServerRequestId);
        var idText = id.ToString(CultureInfo.InvariantCulture);
        await SendRawAsync(parametersJson is null
            ? $"{{\"jsonrpc\":\"2.0\",\"id\":{idText},\"method\":\"{method}\"}}"
            : $"{{\"jsonrpc\":\"2.0\",\"id\":{idText},\"method\":\"{method}\",\"params\":{parametersJson}}}").ConfigureAwait(false);
        return id;
    }

    /// <summary>Writes <paramref name="payload"/> as one frame, unchanged; used to send malformed or unusual messages.</summary>
    public Task SendRawAsync(string payload) => ContentLengthFraming.WriteFrameAsync(_endpoint.Output, payload);

    /// <summary>Closes the server's output cleanly: the client reads end-of-stream after any frames already sent.</summary>
    public void Disconnect() => _endpoint.Disconnect();

    /// <summary>Breaks the server's output abnormally: the client's pending and future reads fail with <paramref name="error"/>.</summary>
    public void Abort(Exception? error = null) => _endpoint.Abort(error);
}

/// <summary>One frame the client sent. Elements are clones, valid after the frame is gone; absent members are <c>default</c>.</summary>
internal sealed record ReceivedMessage(string Raw, string? Method, JsonElement Id, JsonElement Params, JsonElement Result, JsonElement Error);
