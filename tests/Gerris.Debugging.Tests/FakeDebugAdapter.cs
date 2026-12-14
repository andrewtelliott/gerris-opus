using System.Globalization;
using System.Text;
using System.Text.Json;
using Gerris.TestKit;

namespace Gerris.Debugging.Tests;

/// <summary>A request as the fake adapter received it.</summary>
internal sealed record FakeRequest(int Seq, string Command, JsonElement Arguments, string Raw);

/// <summary>
/// A deterministic in-memory debug adapter. The test plays the adapter step by step: it takes each request the
/// client sent (<see cref="ReceiveAsync"/>) and decides when to answer and which events to emit, so every
/// ordering is under the test's control. Framing uses the TestKit oracle, never the product code.
/// </summary>
internal sealed class FakeDebugAdapter
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TransportEndpoint _adapter;
    private readonly TransportEndpoint _client;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _seq;

    public FakeDebugAdapter()
    {
        (_client, _adapter) = InMemoryTransport.CreatePair();
    }

    /// <summary>What the client reads: the adapter's output.</summary>
    public Stream ClientInput => _client.Input;

    /// <summary>What the client writes: the adapter's input.</summary>
    public Stream ClientOutput => _client.Output;

    /// <summary>Every request received so far, in arrival order.</summary>
    public List<FakeRequest> Received { get; } = [];

    public IEnumerable<string> ReceivedCommands => Received.Select(r => r.Command);

    /// <summary>The next message the client sent, as raw JSON; null once the client closed its side.</summary>
    public async Task<string?> ReceiveRawAsync()
    {
        using var patience = new CancellationTokenSource(Patience);
        return await ContentLengthFraming.ReadFrameAsync(_adapter.Input, patience.Token);
    }

    /// <summary>The next request the client sent. Fails the test if the next message is anything else.</summary>
    public async Task<FakeRequest> ReceiveAsync(string? expectedCommand = null)
    {
        var raw = await ReceiveRawAsync() ?? throw new AssertFailedException($"The client closed the connection instead of sending '{expectedCommand ?? "a request"}'.");
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        Assert.AreEqual("request", root.GetProperty("type").GetString(), raw);
        var request = new FakeRequest(
            root.GetProperty("seq").GetInt32(),
            root.GetProperty("command").GetString()!,
            root.TryGetProperty("arguments", out var arguments) ? arguments.Clone() : default,
            raw);
        Received.Add(request);
        if (expectedCommand is not null)
        {
            Assert.AreEqual(expectedCommand, request.Command, $"Unexpected request: {raw}");
        }

        return request;
    }

    public Task RespondAsync(FakeRequest request, string? body = null) =>
        SendAsync(seq => $$"""{"seq":{{seq}},"type":"response","request_seq":{{request.Seq}},"success":true,"command":"{{request.Command}}"{{(body is null ? string.Empty : $",\"body\":{body}")}}}""");

    public Task FailAsync(FakeRequest request, string? message, string? body = null) =>
        SendAsync(seq => $$"""{"seq":{{seq}},"type":"response","request_seq":{{request.Seq}},"success":false,"command":"{{request.Command}}"{{(message is null ? string.Empty : $",\"message\":{JsonSerializer.Serialize(message)}")}}{{(body is null ? string.Empty : $",\"body\":{body}")}}}""");

    public Task EventAsync(string name, string? body = null) =>
        SendAsync(seq => $$"""{"seq":{{seq}},"type":"event","event":"{{name}}"{{(body is null ? string.Empty : $",\"body\":{body}")}}}""");

    /// <summary>Sends any JSON as one framed message; <c>$seq</c> is replaced by the adapter's next sequence number.</summary>
    public Task SendRawAsync(string json) => SendAsync(seq => json.Replace("$seq", seq.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

    /// <summary>
    /// Sends several messages in a single write, so the client finds them in one packet (an adapter that answers
    /// and reports an event back to back). <c>$seq</c> is replaced as in <see cref="SendRawAsync"/>.
    /// </summary>
    public async Task SendTogetherAsync(params string[] messages)
    {
        using var packet = new MemoryStream();
        foreach (var message in messages)
        {
            var body = Encoding.UTF8.GetBytes(message.Replace("$seq", (++_seq).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            packet.Write(header, 0, header.Length);
            packet.Write(body, 0, body.Length);
        }

        await SendBytesAsync(packet.ToArray());
    }

    /// <summary>Writes bytes with no framing applied (for malformed frames).</summary>
    public async Task SendBytesAsync(byte[] bytes)
    {
        await _adapter.Output.WriteAsync(bytes);
        await _adapter.Output.FlushAsync();
    }

    /// <summary>Orderly exit: the client reads end-of-stream.</summary>
    public void Disconnect() => _adapter.Disconnect();

    /// <summary>Crash: the client's read fails.</summary>
    public void Abort() => _adapter.Abort();

    private async Task SendAsync(Func<int, string> message)
    {
        using var patience = new CancellationTokenSource(Patience);
        await _sendGate.WaitAsync(patience.Token);
        try
        {
            await ContentLengthFraming.WriteFrameAsync(_adapter.Output, message(++_seq), patience.Token);
        }
        finally
        {
            _sendGate.Release();
        }
    }
}
