using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Protocol;
using Gerris.TestKit;

namespace Gerris.Platform.Tests.Protocol;

/// <summary>G-158: the writer frames UTF-8 content by byte length and keeps the stream framed under concurrency and failure.</summary>
[TestClass]
public sealed class FramedMessageWriterTests
{
    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    [TestMethod]
    public async Task WriteAsync_NonAsciiContent_HeaderCountsUtf8Bytes()
    {
        using var wire = new MemoryStream();
        var writer = new FramedMessageWriter(wire);

        var result = await writer.WriteAsync(Encoding.UTF8.GetBytes("""{"text":"wörld 😀"}"""));

        Assert.IsTrue(result.IsSuccess, result.ToString());
        Assert.AreEqual("Content-Length: 22\r\n\r\n{\"text\":\"wörld 😀\"}", Encoding.UTF8.GetString(wire.ToArray()));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(4000)]
    [DataRow(4096)]
    [DataRow(250_000)]
    public async Task WriteAsync_AnySize_IsDecodedByAnIndependentReader(int size)
    {
        var payload = string.Create(size, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = (char)('a' + (i % 26));
            }
        });
        using var wire = new MemoryStream();
        var writer = new FramedMessageWriter(wire);

        await writer.WriteAsync(Encoding.UTF8.GetBytes(payload));
        await writer.WriteAsync("\"after\""u8.ToArray());
        wire.Position = 0;

        Assert.AreEqual(payload, await ContentLengthFraming.ReadFrameAsync(wire));
        Assert.AreEqual("\"after\"", await ContentLengthFraming.ReadFrameAsync(wire));
        Assert.IsNull(await ContentLengthFraming.ReadFrameAsync(wire));
    }

    [TestMethod]
    public async Task WriteAsync_ConcurrentWriters_NeverInterleaveMessages()
    {
        const int writers = 8;
        const int perWriter = 150;
        var (client, server) = InMemoryTransport.CreatePair();
        var writer = new FramedMessageWriter(client.Output);

        var sending = Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                // Sizes straddle the single-write threshold so both write paths run concurrently.
                var result = await writer.WriteAsync(Encoding.UTF8.GetBytes($"{w}:{i}:{new string((char)('a' + w), (i * 61) % 9000)}"), Timeout);
                Assert.IsTrue(result.IsSuccess, result.ToString());
            }
        })).ToArray();

        var next = new int[writers];
        for (var received = 0; received < writers * perWriter; received++)
        {
            var frame = await ContentLengthFraming.ReadFrameAsync(server.Input, Timeout);
            var parts = frame!.Split(':');
            var w = int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
            var i = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            Assert.AreEqual(next[w]++, i, "Messages of one writer arrived out of order.");
            Assert.AreEqual(new string((char)('a' + w), (i * 61) % 9000), parts[2]);
        }

        await Task.WhenAll(sending).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [TestMethod]
    public async Task WriterAndReader_OverATransport_RoundTripBothDirections()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        var clientWriter = new FramedMessageWriter(client.Output);
        var serverWriter = new FramedMessageWriter(server.Output);
        using var clientReader = new FramedMessageReader(client.Input);
        using var serverReader = new FramedMessageReader(server.Input);
        var request = Encoding.UTF8.GetBytes("""{"seq":1,"type":"request","command":"évaluer"}""");
        var response = Encoding.UTF8.GetBytes(new string('r', 100_000));

        // The pipe applies backpressure, so the large message is read while it is being written.
        var sent = clientWriter.WriteAsync(request, Timeout).AsTask();
        var atServer = (await serverReader.ReadAsync(Timeout)).Payload.ToArray();
        var replied = serverWriter.WriteAsync(response, Timeout).AsTask();
        var atClient = (await clientReader.ReadAsync(Timeout)).Payload.ToArray();
        var sentResult = await sent;
        var repliedResult = await replied;
        client.Disconnect();
        var end = await serverReader.ReadAsync(Timeout);

        Assert.IsTrue(sentResult.IsSuccess, sentResult.ToString());
        Assert.IsTrue(repliedResult.IsSuccess, repliedResult.ToString());
        CollectionAssert.AreEqual(request, atServer);
        CollectionAssert.AreEqual(response, atClient);
        Assert.AreEqual(FrameReadStatus.EndOfStream, end.Status);
    }

    [TestMethod]
    public async Task WriteAsync_PeerDisconnected_IsIoErrorAndStaysFailed()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        var writer = new FramedMessageWriter(client.Output);
        server.Disconnect();

        var first = await writer.WriteAsync("{}"u8.ToArray(), Timeout);
        var second = await writer.WriteAsync("{}"u8.ToArray(), Timeout);

        Assert.AreEqual(ErrorCodes.ProviderFailure, first.Error!.Code);
        Assert.AreEqual("io_error", first.Error.Details!["reason"]);
        Assert.AreEqual("io_error", second.Error!.Details!["reason"]);
    }

    [TestMethod]
    public async Task WriteAsync_CancelledBeforeTheMessageStarts_WritesNothingAndStaysUsable()
    {
        using var wire = new MemoryStream();
        var writer = new FramedMessageWriter(wire);

        var cancelled = await writer.WriteAsync("\"dropped\""u8.ToArray(), new CancellationToken(canceled: true));
        var written = await writer.WriteAsync("\"kept\""u8.ToArray());

        Assert.AreEqual(ErrorCodes.Cancelled, cancelled.Error!.Code);
        Assert.IsTrue(written.IsSuccess, written.ToString());
        Assert.AreEqual("Content-Length: 6\r\n\r\n\"kept\"", Encoding.UTF8.GetString(wire.ToArray()));
    }

    [TestMethod]
    public async Task WriteAsync_CancelledInsideAMessage_BreaksTheStreamForLaterWrites()
    {
        var stream = new StalledWriteStream();
        var writer = new FramedMessageWriter(stream);
        using var cancellation = new CancellationTokenSource();

        var pending = writer.WriteAsync("{}"u8.ToArray(), cancellation.Token).AsTask();
        await stream.Stalled.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();
        var interrupted = await pending.WaitAsync(TimeSpan.FromSeconds(30));
        var later = await writer.WriteAsync("{}"u8.ToArray(), Timeout);

        Assert.AreEqual(ErrorCodes.Cancelled, interrupted.Error!.Code);
        // Part of the first message may be on the wire, so another message would be read as its content.
        Assert.AreEqual(ErrorCodes.ProviderFailure, later.Error!.Code);
        Assert.AreEqual("broken_frame", later.Error.Details!["reason"]);
        Assert.AreEqual(1, stream.WriteCalls);
    }

    /// <summary>A stream whose writes never complete until they are cancelled (a peer that stopped reading).</summary>
    private sealed class StalledWriteStream : Stream
    {
        private readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Stalled => _stalled.Task;

        public int WriteCalls { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            _stalled.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
