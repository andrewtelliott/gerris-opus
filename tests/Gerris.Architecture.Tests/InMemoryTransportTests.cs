using System.Text;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-016: in-memory framed transport exchanges messages and simulates disconnects deterministically.</summary>
[TestClass]
public sealed class InMemoryTransportTests
{
    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    [TestMethod]
    public async Task Frames_RequestThenResponse_RoundTripBothDirections()
    {
        var (client, server) = InMemoryTransport.CreatePair();

        await ContentLengthFraming.WriteFrameAsync(client.Output, """{"jsonrpc":"2.0","id":1,"method":"initialize"}""", Timeout);
        var request = await ContentLengthFraming.ReadFrameAsync(server.Input, Timeout);
        await ContentLengthFraming.WriteFrameAsync(server.Output, """{"jsonrpc":"2.0","id":1,"result":{}}""", Timeout);
        var response = await ContentLengthFraming.ReadFrameAsync(client.Input, Timeout);

        Assert.AreEqual("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""", request);
        Assert.AreEqual("""{"jsonrpc":"2.0","id":1,"result":{}}""", response);
    }

    [TestMethod]
    public async Task Frames_NonAsciiPayload_ContentLengthCountsUtf8Bytes()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        const string payload = """{"text":"wörld 😀"}""";

        await ContentLengthFraming.WriteFrameAsync(client.Output, payload, Timeout);
        var header = new byte[Encoding.ASCII.GetByteCount($"Content-Length: {Encoding.UTF8.GetByteCount(payload)}\r\n\r\n")];
        await server.Input.ReadExactlyAsync(header, Timeout);
        var body = new byte[Encoding.UTF8.GetByteCount(payload)];
        await server.Input.ReadExactlyAsync(body, Timeout);

        Assert.AreEqual($"Content-Length: {Encoding.UTF8.GetByteCount(payload)}\r\n\r\n", Encoding.ASCII.GetString(header));
        Assert.AreEqual(payload, Encoding.UTF8.GetString(body));
    }

    [TestMethod]
    public async Task Frames_ThousandsConcurrentEachWay_ArriveInOrder()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        const int count = 2000;

        var toServer = Task.Run(async () =>
        {
            for (var i = 0; i < count; i++)
            {
                await ContentLengthFraming.WriteFrameAsync(client.Output, $"c{i}", Timeout);
            }
        });
        var toClient = Task.Run(async () =>
        {
            for (var i = 0; i < count; i++)
            {
                await ContentLengthFraming.WriteFrameAsync(server.Output, $"s{i}", Timeout);
            }
        });
        var serverReceived = new List<string>();
        var clientReceived = new List<string>();
        var readServer = Task.Run(async () =>
        {
            for (var i = 0; i < count; i++)
            {
                serverReceived.Add((await ContentLengthFraming.ReadFrameAsync(server.Input, Timeout))!);
            }
        });
        var readClient = Task.Run(async () =>
        {
            for (var i = 0; i < count; i++)
            {
                clientReceived.Add((await ContentLengthFraming.ReadFrameAsync(client.Input, Timeout))!);
            }
        });
        await Task.WhenAll(toServer, toClient, readServer, readClient);

        CollectionAssert.AreEqual(Enumerable.Range(0, count).Select(i => $"c{i}").ToList(), serverReceived);
        CollectionAssert.AreEqual(Enumerable.Range(0, count).Select(i => $"s{i}").ToList(), clientReceived);
    }

    [TestMethod]
    public async Task Disconnect_AfterPendingFrame_PeerReadsFrameThenEndOfStream()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        var pendingRead = ContentLengthFraming.ReadFrameAsync(client.Input, Timeout);

        await ContentLengthFraming.WriteFrameAsync(server.Output, "last", Timeout);
        server.Disconnect();

        Assert.AreEqual("last", await pendingRead);
        Assert.IsNull(await ContentLengthFraming.ReadFrameAsync(client.Input, Timeout));
    }

    [TestMethod]
    public async Task Disconnect_ThenPeerWrites_ThrowsIOException()
    {
        var (client, server) = InMemoryTransport.CreatePair();

        server.Disconnect();

        await Assert.ThrowsExactlyAsync<IOException>(() => ContentLengthFraming.WriteFrameAsync(client.Output, "late", Timeout));
    }

    [TestMethod]
    public async Task Disconnect_InsideFrame_PeerReadThrowsEndOfStream()
    {
        var (client, server) = InMemoryTransport.CreatePair();

        await server.Output.WriteAsync(Encoding.ASCII.GetBytes("Content-Length: 10\r\n\r\nabc"), Timeout);
        await server.Output.FlushAsync(Timeout);
        server.Disconnect();

        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => ContentLengthFraming.ReadFrameAsync(client.Input, Timeout));
    }

    [TestMethod]
    public async Task Abort_WithPendingRead_FaultsPeerReadWithError()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        var pendingRead = ContentLengthFraming.ReadFrameAsync(client.Input, Timeout);

        server.Abort(new IOException("adapter crashed"));

        var error = await Assert.ThrowsExactlyAsync<IOException>(() => pendingRead);
        Assert.AreEqual("adapter crashed", error.Message);
    }
}
