using System.Text;
using Gerris.Core.Results;
using Gerris.Platform.Protocol;
using Gerris.TestKit;

namespace Gerris.Platform.Tests.Protocol;

/// <summary>G-158: fragmented packets, multiple packets, invalid length and unexpected EOF are handled.</summary>
[TestClass]
public sealed class FramedMessageReaderTests
{
    private static readonly string[] Messages =
    [
        """{"seq":1,"type":"request","command":"initialize"}""",
        string.Empty,
        """{"text":"wörld 😀 日本語"}""",
        // Larger than the reader's initial and retained buffers, with multi-byte characters throughout.
        new StringBuilder().Insert(0, "0123456789é", 12_000).ToString(),
        """{"seq":2,"type":"event","event":"stopped"}""",
    ];

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(7)]
    [DataRow(64)]
    [DataRow(4096)]
    [DataRow(100_000)]
    [DataRow(int.MaxValue)]
    public async Task ReadAsync_FragmentedAtAnyChunkSize_DecodesEveryMessage(int chunkSize)
    {
        var wire = await EncodeAsync(Messages);
        using var reader = new FramedMessageReader(new ScriptedStream(ScriptedStream.Split(wire, chunkSize)));

        var decoded = new List<string>();
        FrameReadResult result;
        while ((result = await reader.ReadAsync()).Status == FrameReadStatus.Frame)
        {
            decoded.Add(Encoding.UTF8.GetString(result.Payload.Span));
        }

        Assert.AreEqual(FrameReadStatus.EndOfStream, result.Status, result.Error?.ToString());
        CollectionAssert.AreEqual(Messages, decoded);
        Assert.AreEqual(FrameReadStatus.EndOfStream, (await reader.ReadAsync()).Status);
    }

    [TestMethod]
    public async Task ReadAsync_SeveralMessagesInOnePacket_ReturnsEachWithoutReadingAgain()
    {
        var stream = new ScriptedStream([await EncodeAsync("first", "second", "third")]);
        using var reader = new FramedMessageReader(stream);

        var first = Text(await reader.ReadAsync());
        var second = Text(await reader.ReadAsync());
        var third = Text(await reader.ReadAsync());
        var readsForThreeMessages = stream.ReadCalls;
        var end = await reader.ReadAsync();

        Assert.AreEqual("first", first);
        Assert.AreEqual("second", second);
        Assert.AreEqual("third", third);
        Assert.AreEqual(1, readsForThreeMessages);
        Assert.AreEqual(FrameReadStatus.EndOfStream, end.Status);
    }

    [TestMethod]
    [DataRow("Content-Length: -1\r\n\r\n")]
    [DataRow("Content-Length: abc\r\n\r\n")]
    [DataRow("Content-Length: \r\n\r\n")]
    [DataRow("Content-Length: 1 2\r\n\r\n")]
    [DataRow("Content-Length: +2\r\n\r\n")]
    [DataRow("Content-Length: 0x2\r\n\r\n")]
    [DataRow("Content-Length: 2.0\r\n\r\n")]
    [DataRow("Content-Length: ٢\r\n\r\n")]
    [DataRow("Content-Type: application/json\r\n\r\n")]
    [DataRow("Content-Length: 2\r\nContent-Length: 2\r\n\r\n")]
    [DataRow("Content-Length 2\r\n\r\n")]
    [DataRow(": 2\r\n\r\n")]
    [DataRow("Content-Length : 2\r\n\r\n")]
    [DataRow("Content-Length: 2\r\nX-Näme: v\r\n\r\n")]
    [DataRow("\r\n\r\n")]
    public async Task ReadAsync_InvalidLengthOrHeader_FailsAndStaysFailed(string header)
    {
        using var reader = new FramedMessageReader(new ScriptedStream([Encoding.UTF8.GetBytes(header + "{}"), await EncodeAsync("valid")]));

        var first = await reader.ReadAsync();
        var second = await reader.ReadAsync();

        AssertFailed(first, ErrorCodes.ProviderFailure, "invalid_header");
        // The position of the next message is unknown, so the reader never resynchronizes on later input.
        AssertFailed(second, ErrorCodes.ProviderFailure, "invalid_header");
    }

    [TestMethod]
    [DataRow("1025")]
    [DataRow("2147483648")]
    [DataRow("4294967297")]
    [DataRow("18446744073709551617")]
    [DataRow("2147483647")]
    [DataRow("9999999999999999999999999999999999999999")]
    public async Task ReadAsync_ContentLengthBeyondLimit_FailsWithoutReadingTheBody(string length)
    {
        var header = Encoding.ASCII.GetBytes($"Content-Length: {length}\r\n\r\n");
        var stream = new ScriptedStream(ScriptedStream.Endless((byte)'x').Prepend(header));
        using var reader = new FramedMessageReader(stream, new FramingLimits(MaxBodyBytes: 1024));

        var result = await reader.ReadAsync();

        AssertFailed(result, ErrorCodes.LimitExceeded, "body_too_large");
        Assert.AreEqual("1024", result.Error!.Details!["limit"]);
        Assert.IsLessThan(64 * 1024, stream.BytesRead);
    }

    [TestMethod]
    public async Task ReadAsync_ContentLengthAtLimit_IsAccepted()
    {
        var payload = new string('x', 1024);
        using var reader = new FramedMessageReader(new ScriptedStream([await EncodeAsync(payload)]), new FramingLimits(MaxBodyBytes: 1024));

        Assert.AreEqual(payload, Text(await reader.ReadAsync()));
    }

    [TestMethod]
    public async Task ReadAsync_MaximalContentLength_RejectsWithoutAllocatingTheBody()
    {
        var stream = new ScriptedStream([Encoding.ASCII.GetBytes("Content-Length: 2147483647\r\n\r\n")]);
        using var reader = new FramedMessageReader(stream);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = await reader.ReadAsync();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        AssertFailed(result, ErrorCodes.LimitExceeded, "body_too_large");
        Assert.IsLessThan(1024 * 1024, allocated, $"Rejecting the header allocated {allocated} bytes.");
    }

    [TestMethod]
    public async Task ReadAsync_DeclaredBodyLargerThanReceived_AllocatesOnlyWhatArrived()
    {
        var stream = new ScriptedStream([Encoding.ASCII.GetBytes("Content-Length: 33554432\r\n\r\n{\"id\":1}")]);
        using var reader = new FramedMessageReader(stream);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = await reader.ReadAsync();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        AssertFailed(result, ErrorCodes.ProviderFailure, "unexpected_eof");
        Assert.IsLessThan(1024 * 1024, allocated, $"A 32 MiB declared body with 8 bytes received allocated {allocated} bytes.");
    }

    [TestMethod]
    public async Task ReadAsync_HeaderThatNeverEnds_FailsAtTheHeaderLimit()
    {
        var stream = new ScriptedStream(ScriptedStream.Endless((byte)'A'));
        using var reader = new FramedMessageReader(stream, new FramingLimits(MaxHeaderBytes: 256));

        var result = await reader.ReadAsync();

        AssertFailed(result, ErrorCodes.LimitExceeded, "header_too_large");
        Assert.IsLessThan(64 * 1024, stream.BytesRead);
    }

    [TestMethod]
    [DataRow(256, true)]
    [DataRow(257, false)]
    public async Task ReadAsync_HeaderSize_IsBoundedIncludingItsTerminator(int headerBytes, bool accepted)
    {
        const string lengthField = "Content-Length: 2\r\n";
        var padding = new string('p', headerBytes - lengthField.Length - "X-Pad: \r\n\r\n".Length);
        var header = $"X-Pad: {padding}\r\n{lengthField}\r\n";
        Assert.AreEqual(headerBytes, header.Length);
        using var reader = new FramedMessageReader(new ScriptedStream([Encoding.ASCII.GetBytes(header + "{}")]), new FramingLimits(MaxHeaderBytes: 256));

        var result = await reader.ReadAsync();

        if (accepted)
        {
            Assert.AreEqual("{}", Text(result));
        }
        else
        {
            AssertFailed(result, ErrorCodes.LimitExceeded, "header_too_large");
        }
    }

    [TestMethod]
    [DataRow("Content-Len")]
    [DataRow("Content-Length: 10\r\n")]
    [DataRow("Content-Length: 10\r\n\r\n")]
    [DataRow("Content-Length: 10\r\n\r\n{\"a\":")]
    public async Task ReadAsync_StreamEndsInsideAMessage_IsUnexpectedEof(string truncated)
    {
        var wire = (await EncodeAsync("complete")).Concat(Encoding.ASCII.GetBytes(truncated)).ToArray();
        using var reader = new FramedMessageReader(new ScriptedStream(ScriptedStream.Split(wire, 5)));

        var complete = Text(await reader.ReadAsync());
        var result = await reader.ReadAsync();

        Assert.AreEqual("complete", complete);
        AssertFailed(result, ErrorCodes.ProviderFailure, "unexpected_eof");
        AssertFailed(await reader.ReadAsync(), ErrorCodes.ProviderFailure, "unexpected_eof");
    }

    [TestMethod]
    public async Task ReadAsync_EmptyStream_IsEndOfStream()
    {
        using var reader = new FramedMessageReader(new ScriptedStream([]));

        var result = await reader.ReadAsync();

        Assert.AreEqual(FrameReadStatus.EndOfStream, result.Status);
        Assert.IsNull(result.Error);
    }

    [TestMethod]
    [DataRow("content-length: 2\r\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n")]
    [DataRow("Content-Type: application/vscode-jsonrpc; charset=utf-8\r\nCONTENT-LENGTH:2\r\n\r\n")]
    [DataRow("Content-Length:\t 2 \r\n\r\n")]
    [DataRow("Content-Length: 0002\r\n\r\n")]
    public async Task ReadAsync_OtherFieldsAndFieldNameCase_AreAccepted(string header)
    {
        using var reader = new FramedMessageReader(new ScriptedStream([Encoding.ASCII.GetBytes(header + "{}")]));

        Assert.AreEqual("{}", Text(await reader.ReadAsync()));
    }

    [TestMethod]
    [DataRow(9)]
    [DataRow(21)]
    [DataRow(30)]
    public async Task ReadAsync_CancelledInsideAMessage_ResumesWithoutLosingBytes(int splitAt)
    {
        // "Content-Length: 17\r\n\r\n" is 22 bytes: the splits fall inside the header, inside its terminator and
        // inside the content.
        var wire = await EncodeAsync("""{"resumed":"yes"}""", "next");
        var stream = new ScriptedStream([wire[..splitAt], null, wire[splitAt..]]);
        using var reader = new FramedMessageReader(stream);
        using var cancellation = new CancellationTokenSource();

        var pending = reader.ReadAsync(cancellation.Token).AsTask();
        await stream.Paused.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();
        var cancelled = await pending.WaitAsync(TimeSpan.FromSeconds(30));
        stream.Resume();
        var resumed = Text(await reader.ReadAsync());
        var next = Text(await reader.ReadAsync());

        Assert.AreEqual(FrameReadStatus.Failed, cancelled.Status);
        Assert.AreEqual(ErrorCodes.Cancelled, cancelled.Error!.Code);
        Assert.AreEqual("""{"resumed":"yes"}""", resumed);
        Assert.AreEqual("next", next);
    }

    [TestMethod]
    public async Task ReadAsync_TransportFails_IsIoErrorAfterDeliveringCompleteMessages()
    {
        var wire = (await EncodeAsync("delivered")).Concat("Content-Length: 5\r\n\r\nab"u8.ToArray()).ToArray();
        using var reader = new FramedMessageReader(new ScriptedStream([wire], new IOException("Broken pipe\nsecond line")));

        var delivered = Text(await reader.ReadAsync());
        var result = await reader.ReadAsync();

        Assert.AreEqual("delivered", delivered);
        AssertFailed(result, ErrorCodes.ProviderFailure, "io_error");
        Assert.AreEqual("Reading a message failed: IOException: Broken pipe", result.Error!.Message);
        AssertFailed(await reader.ReadAsync(), ErrorCodes.ProviderFailure, "io_error");
    }

    [TestMethod]
    public async Task ReadAsync_PeerAbortsTransport_IsIoError()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        using var reader = new FramedMessageReader(client.Input);
        await server.Output.WriteAsync("Content-Length: 50\r\n\r\n{"u8.ToArray());
        await server.Output.FlushAsync();

        var pending = reader.ReadAsync().AsTask();
        server.Abort();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(30));

        AssertFailed(result, ErrorCodes.ProviderFailure, "io_error");
    }

    [TestMethod]
    public void Constructor_LimitsThatCannotHoldAHeader_AreRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new FramedMessageReader(Stream.Null, new FramingLimits(MaxHeaderBytes: 8)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new FramedMessageReader(Stream.Null, new FramingLimits(MaxBodyBytes: -1)));
    }

    /// <summary>Encodes with the TestKit oracle, which shares no code with the product framing.</summary>
    internal static async Task<byte[]> EncodeAsync(params string[] payloads)
    {
        using var wire = new MemoryStream();
        foreach (var payload in payloads)
        {
            await ContentLengthFraming.WriteFrameAsync(wire, payload);
        }

        return wire.ToArray();
    }

    private static string Text(FrameReadResult result)
    {
        Assert.AreEqual(FrameReadStatus.Frame, result.Status, result.Error?.ToString());
        return Encoding.UTF8.GetString(result.Payload.Span);
    }

    private static void AssertFailed(FrameReadResult result, string code, string reason)
    {
        Assert.AreEqual(FrameReadStatus.Failed, result.Status);
        Assert.AreEqual(code, result.Error!.Code, result.Error.Message);
        Assert.AreEqual(reason, result.Error.Details!["reason"], result.Error.Message);
        Assert.IsTrue(result.Payload.IsEmpty);
    }
}
