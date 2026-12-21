using System.Globalization;
using System.Text;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Languages.Lsp;
using Gerris.Platform.Protocol;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Lsp;

/// <summary>
/// G-112: fragmented and combined Content-Length messages decode; malformed frames are rejected. Wire bytes are
/// built and checked with the TestKit's independent <see cref="ContentLengthFraming"/>.
/// </summary>
[TestClass]
public sealed class JsonRpcChannelTests
{
    // Larger than the frame reader's initial buffer, with a two-byte character at every other position.
    private static readonly string BigText = string.Concat(Enumerable.Repeat("é0", 20_000));

    private static readonly string[] Payloads =
    [
        """{"jsonrpc": "2.0", "method": "subtract", "params": [42, 23], "id": 1}""",
        """{"jsonrpc":"2.0","method":"initialized"}""",
        """{"jsonrpc":"2.0","id":"req-ü","method":"textDocument/hover","params":{"text":"wörld 😀 日本語"}}""",
        """{"jsonrpc":"2.0","id":1,"result":{"contents":"ok"}}""",
        """{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Parse error","data":{"at":3}}}""",
        """{"jsonrpc":"2.0","method":"big","params":["<big>"]}""".Replace("<big>", BigText, StringComparison.Ordinal),
    ];

    private static readonly string[] Decoded =
    [
        "request 1 subtract [42, 23]",
        "notification initialized <none>",
        """request "req-ü" textDocument/hover {"text":"wörld 😀 日本語"}""",
        """result 1 {"contents":"ok"}""",
        """error null -32700 Parse error {"at":3}""",
        """notification big ["<big>"]""".Replace("<big>", BigText, StringComparison.Ordinal),
    ];

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(7)]
    [DataRow(64)]
    [DataRow(4096)]
    [DataRow(int.MaxValue)]
    public async Task ReadAsync_FragmentedAtAnyChunkSize_DecodesEveryMessageInOrder(int chunkSize)
    {
        // At chunk size 1 every multi-byte character, header and terminator is split across reads.
        using var channel = new JsonRpcChannel(new ChunkedStream(await FramesAsync(Payloads), chunkSize), Stream.Null);

        var decoded = new List<string>();
        JsonRpcReadResult result;
        while ((result = await channel.ReadAsync()).Status == JsonRpcReadStatus.Message)
        {
            decoded.Add(Describe(result));
        }

        Assert.AreEqual("end of stream", Describe(result));
        CollectionAssert.AreEqual(Decoded, decoded);
        Assert.AreEqual(JsonRpcReadStatus.EndOfStream, (await channel.ReadAsync()).Status);
    }

    [TestMethod]
    public async Task ReadAsync_SeveralFramesInOneRead_ReturnsEachWithoutReadingAgain()
    {
        var stream = new ChunkedStream(await FramesAsync(Payloads[..5]), int.MaxValue);
        using var channel = new JsonRpcChannel(stream, Stream.Null);

        var decoded = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            decoded.Add(Describe(await channel.ReadAsync()));
        }

        var readsForFiveMessages = stream.ReadCalls;
        var end = await channel.ReadAsync();

        CollectionAssert.AreEqual(Decoded[..5], decoded);
        Assert.AreEqual(1, readsForFiveMessages);
        Assert.AreEqual(JsonRpcReadStatus.EndOfStream, end.Status);
    }

    [TestMethod]
    public async Task ReadAsync_MemberOrderOptionalMembersAndIdForms_AreDecodedExactly()
    {
        var decoded = await DecodeAsync(
            """{"id":0,"params":[],"method":"m","jsonrpc":"2.0"}""",
            """{"jsonrpc":"2.0","id":"0","method":"m"}""",
            """{"jsonrpc":"2.0","method":"m","params":{},"extra":{"deep":[1,{"x":null}]}}""",
            """{"jsonrpc":"2.0","id":0,"result":null}""",
            """{"jsonrpc":"2.0","id":null,"result":false}""",
            """{"jsonrpc":"2.0","id":9007199254740993,"result":0}""",
            """{"jsonrpc":"2.0","id":-1,"result":[]}""",
            """{"jsonrpc":"2.0","id":5,"error":{"code":1,"message":"m","data":null}}""",
            """{"jsonrpc":"2.0","id":6,"error":{"code":2,"message":"m"}}""");

        string[] expected =
        [
            "request 0 m []",
            // The string "0" and the number 0 are different ids; an omitted params member stays absent.
            """request "0" m <none>""",
            "notification m {}",
            // Id 0 is an id, not "no id"; a null result is a value, not "no result".
            "result 0 null",
            "result null false",
            // Beyond the integers a double can hold: the id must not lose precision.
            "result 9007199254740993 0",
            "result -1 []",
            "error 5 1 m null",
            "error 6 2 m <none>",
        ];
        CollectionAssert.AreEqual(expected, decoded);
    }

    [TestMethod]
    public async Task ReadAsync_NullPlaceholdersFromLenientPeers_AreTreatedAsAbsentMembers()
    {
        var decoded = await DecodeAsync(
            """{"jsonrpc":"2.0","method":"m","params":null}""",
            """{"jsonrpc":"2.0","id":3,"result":19,"error":null}""",
            """{"jsonrpc":"2.0","id":4,"result":null,"error":{"code":-32601,"message":"Method not found"}}""");

        string[] expected =
        [
            "notification m <none>",
            "result 3 19",
            "error 4 -32601 Method not found <none>",
        ];
        CollectionAssert.AreEqual(expected, decoded);
    }

    [TestMethod]
    public async Task ReadAsync_ValuesNestedDeeperThanTheJsonDefault_AreDecoded()
    {
        // A selection range nests one object per syntax level; System.Text.Json stops at 64 unless told otherwise.
        var nested = new string('[', 200) + new string(']', 200);

        var decoded = await DecodeAsync("""{"jsonrpc":"2.0","id":1,"result":""" + nested + "}");

        Assert.AreEqual($"result 1 {nested}", decoded[0]);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    // JSON-RPC 2.0 section 7, "rpc call with invalid JSON" and "rpc call Batch, invalid JSON".
    [DataRow("""{"jsonrpc": "2.0", "method": "foobar, "params": "bar", "baz]""")]
    [DataRow("""[{"jsonrpc": "2.0", "method": "sum", "params": [1,2,4], "id": "1"},{"jsonrpc": "2.0", "method"]""")]
    [DataRow("""{"jsonrpc":"2.0","method":"m"} x""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"method":"m"}{"jsonrpc":"2.0","id":2,"method":"m"}""")]
    [DataRow("""{"jsonrpc":"2.0","method":"m",}""")]
    [DataRow("""{"jsonrpc":"2.0","method":"m","params":[1""")]
    [DataRow("""{'jsonrpc':'2.0','method':'m'}""")]
    [DataRow("""/* c */ {"jsonrpc":"2.0","method":"m"}""")]
    [DataRow("[1,2")]
    [DataRow("42 43")]
    // A syntax error is a parse error even after members that are already structurally wrong.
    [DataRow("""{"jsonrpc":"1.0","method":7,"params":}""")]
    // An unpaired surrogate escape cannot be turned into a method name.
    [DataRow("""{"jsonrpc":"2.0","method":"\ud800"}""")]
    public async Task ReadAsync_ContentThatIsNotJson_IsAParseErrorAndTheNextMessageStillDecodes(string content)
    {
        var failure = await AssertRejectedAsync(Encoding.UTF8.GetBytes(content), JsonRpcDecodeFailureKind.ParseError);

        Assert.AreEqual(-32700, failure.ReplyCode);
        Assert.IsNull(failure.Id);
    }

    [TestMethod]
    public async Task ReadAsync_ContentInAnotherEncoding_IsAParseErrorAndTheNextMessageStillDecodes()
    {
        // Latin-1 "é" is the single byte 0xE9, which is not UTF-8 when a quote follows it.
        var content = Encoding.Latin1.GetBytes("""{"jsonrpc":"2.0","method":"m","params":["é"]}""");

        var failure = await AssertRejectedAsync(content, JsonRpcDecodeFailureKind.ParseError);

        Assert.AreEqual(-32700, failure.ReplyCode);
    }

    [TestMethod]
    // JSON-RPC 2.0 section 7: invalid Request object, empty Array, invalid Batch, and the batch member {"foo": "boo"}.
    [DataRow("""{"jsonrpc": "2.0", "method": 1, "params": "bar"}""")]
    [DataRow("[]")]
    [DataRow("[1]")]
    [DataRow("""{"foo": "boo"}""")]
    // A well-formed batch: valid JSON-RPC, but not a message the Language Server Protocol has.
    [DataRow("""[{"jsonrpc":"2.0","method":"a","id":1},{"jsonrpc":"2.0","method":"b"}]""")]
    [DataRow("""{"jsonrpc":"2.0"}""")]
    [DataRow("42")]
    [DataRow("\"text\"")]
    [DataRow("null")]
    [DataRow("true")]
    // "jsonrpc" missing or not exactly the string "2.0".
    [DataRow("""{"method":"m","id":1}""")]
    [DataRow("""{"jsonrpc":"1.0","method":"m","id":1}""")]
    [DataRow("""{"jsonrpc":"2","method":"m"}""")]
    [DataRow("""{"jsonrpc":2.0,"method":"m"}""")]
    [DataRow("""{"jsonrpc":null,"method":"m"}""")]
    // Ids that are not an integer or a string.
    [DataRow("""{"jsonrpc":"2.0","id":true,"method":"m"}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1.5,"method":"m"}""")]
    [DataRow("""{"jsonrpc":"2.0","id":{"n":1},"method":"m"}""")]
    [DataRow("""{"jsonrpc":"2.0","id":[1],"method":"m"}""")]
    [DataRow("""{"jsonrpc":"2.0","id":null,"method":"m"}""")]
    // Method that is not a string; params that is not structured.
    [DataRow("""{"jsonrpc":"2.0","method":null,"id":1}""")]
    [DataRow("""{"jsonrpc":"2.0","method":["m"]}""")]
    [DataRow("""{"jsonrpc":"2.0","method":"m","params":"bar"}""")]
    [DataRow("""{"jsonrpc":"2.0","method":"m","params":42}""")]
    public async Task ReadAsync_JsonThatIsNotARequest_IsAnInvalidRequestAndTheNextMessageStillDecodes(string content)
    {
        var failure = await AssertRejectedAsync(Encoding.UTF8.GetBytes(content), JsonRpcDecodeFailureKind.InvalidRequest);

        Assert.AreEqual(-32600, failure.ReplyCode);
    }

    [TestMethod]
    // No id, or an id of the wrong type.
    [DataRow("""{"jsonrpc":"2.0","result":19}""")]
    [DataRow("""{"jsonrpc":"2.0","id":true,"result":19}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1.5,"result":19}""")]
    [DataRow("""{"jsonrpc":"2.0","id":[1],"error":{"code":1,"message":"m"}}""")]
    // "jsonrpc" missing or wrong.
    [DataRow("""{"id":1,"result":19}""")]
    [DataRow("""{"jsonrpc":"2","id":1,"result":19}""")]
    // Both result and error, or an error without a result that is no error object.
    [DataRow("""{"jsonrpc":"2.0","id":1,"result":19,"error":{"code":-32603,"message":"Internal error"}}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"error":null}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"error":"boom"}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"error":[]}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"error":{"message":"no code"}}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"error":{"code":"-32603","message":"text code"}}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"error":{"code":1.5,"message":"fraction"}}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"error":{"code":-32603}}""")]
    [DataRow("""{"jsonrpc":"2.0","id":1,"error":{"code":-32603,"message":7}}""")]
    public async Task ReadAsync_JsonThatIsNotAResponse_IsAnInvalidResponseAndTheNextMessageStillDecodes(string content)
    {
        var failure = await AssertRejectedAsync(Encoding.UTF8.GetBytes(content), JsonRpcDecodeFailureKind.InvalidResponse);

        // A response is never answered, so there is no code to answer with.
        Assert.IsNull(failure.ReplyCode);
    }

    [TestMethod]
    public async Task ReadAsync_InvalidMessageWithAReadableId_ReportsTheId()
    {
        var response = await AssertRejectedAsync("""{"jsonrpc":"2.0","id":5,"error":"boom"}"""u8.ToArray(), JsonRpcDecodeFailureKind.InvalidResponse);
        var request = await AssertRejectedAsync("""{"jsonrpc":"2.0","id":"r1","method":7}"""u8.ToArray(), JsonRpcDecodeFailureKind.InvalidRequest);
        var unreadable = await AssertRejectedAsync("""{"jsonrpc":"2.0","id":[5],"method":7}"""u8.ToArray(), JsonRpcDecodeFailureKind.InvalidRequest);

        // The waiting request 5 can be failed and the sender of "r1" answered; without an id only null is left.
        Assert.AreEqual(new JsonRpcId(5), response.Id);
        Assert.AreEqual(new JsonRpcId("r1"), request.Id);
        Assert.IsNull(unreadable.Id);
    }

    [TestMethod]
    [DataRow("Content-Length: abc\r\n\r\n")]
    [DataRow("Content-Length: -1\r\n\r\n")]
    [DataRow("Content-Length 2\r\n\r\n")]
    [DataRow("Content-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n")]
    public async Task ReadAsync_BadHeader_FailsTheChannelForGood(string header)
    {
        var wire = (await FramesAsync(Payloads[1]))
            .Concat(Encoding.ASCII.GetBytes(header + "{}"))
            .Concat(await FramesAsync(Payloads[1]))
            .ToArray();
        using var channel = new JsonRpcChannel(new MemoryStream(wire), Stream.Null);

        var before = await channel.ReadAsync();
        var failed = await channel.ReadAsync();
        var after = await channel.ReadAsync();

        Assert.AreEqual(Decoded[1], Describe(before));
        AssertFailed(failed, ErrorCodes.ProviderFailure, "invalid_header");
        // Where the next message starts is unknown, so the valid frame behind the bad header is never decoded.
        AssertFailed(after, ErrorCodes.ProviderFailure, "invalid_header");
    }

    [TestMethod]
    public async Task ReadAsync_FrameLargerThanTheLimit_FailsTheChannelForGood()
    {
        var small = """{"jsonrpc":"2.0","method":"small"}""";
        var large = """{"jsonrpc":"2.0","method":"<name>"}""".Replace("<name>", new string('m', 100), StringComparison.Ordinal);
        using var channel = new JsonRpcChannel(new MemoryStream(await FramesAsync(small, large, small)), Stream.Null, new FramingLimits(MaxBodyBytes: 64));

        var before = await channel.ReadAsync();
        var failed = await channel.ReadAsync();
        var after = await channel.ReadAsync();

        Assert.AreEqual("notification small <none>", Describe(before));
        AssertFailed(failed, ErrorCodes.LimitExceeded, "body_too_large");
        AssertFailed(after, ErrorCodes.LimitExceeded, "body_too_large");
    }

    [TestMethod]
    public async Task ReadAsync_NestingBeyondTheDepthLimit_IsAParseErrorAndTheNextMessageStillDecodes()
    {
        var nested = """{"jsonrpc":"2.0","method":"m","params":""" + new string('[', 5000) + new string(']', 5000) + "}";
        using var channel = new JsonRpcChannel(new MemoryStream(await FramesAsync(nested, """{"jsonrpc":"2.0","method":"next"}""")), Stream.Null);

        var rejected = await channel.ReadAsync();
        var next = await channel.ReadAsync();

        Assert.AreEqual(JsonRpcReadStatus.Invalid, rejected.Status, Describe(rejected));
        Assert.AreEqual(JsonRpcDecodeFailureKind.ParseError, rejected.Invalid!.Kind, rejected.Invalid.Message);
        Assert.AreEqual("notification next <none>", Describe(next));
    }

    [TestMethod]
    public async Task ReadAsync_StreamEndsInsideAFrame_FailsInsteadOfReportingEndOfStream()
    {
        var wire = (await FramesAsync(Payloads[1])).Concat("Content-Length: 50\r\n\r\n{\"jsonrpc\":"u8.ToArray()).ToArray();
        using var channel = new JsonRpcChannel(new ChunkedStream(wire, 5), Stream.Null);

        var before = await channel.ReadAsync();
        var failed = await channel.ReadAsync();

        Assert.AreEqual(Decoded[1], Describe(before));
        AssertFailed(failed, ErrorCodes.ProviderFailure, "unexpected_eof");
    }

    [TestMethod]
    public async Task ReadAsync_Cancelled_ReportsCancelledAndTheNextReadStillDecodes()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        using var channel = new JsonRpcChannel(client.Input, client.Output);
        using var cancellation = new CancellationTokenSource();

        var pending = channel.ReadAsync(cancellation.Token).AsTask();
        await cancellation.CancelAsync();
        var cancelled = await pending.WaitAsync(TimeSpan.FromSeconds(30));
        await ContentLengthFraming.WriteFrameAsync(server.Output, Payloads[1]);
        var next = await channel.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.AreEqual(JsonRpcReadStatus.Failed, cancelled.Status, Describe(cancelled));
        Assert.AreEqual(ErrorCodes.Cancelled, cancelled.Error!.Code);
        Assert.AreEqual(Decoded[1], Describe(next));
    }

    [TestMethod]
    public async Task WriteAsync_EachMessageKind_IsOneContentLengthFrameOfSpecShapedUtf8Json()
    {
        using var output = new MemoryStream();
        using var channel = new JsonRpcChannel(Stream.Null, output);
        JsonRpcMessage[] messages =
        [
            new JsonRpcRequest(1, "textDocument/hover", Json("""{ "line": 3 }""")),
            new JsonRpcNotification("textDocument/didChange", Json("""{"text":"wörld 😀 日本語"}""")),
            new JsonRpcNotification("initialized"),
            new JsonRpcRequest("a", "shutdown"),
            JsonRpcResponse.Success("a"),
            JsonRpcResponse.Success(0, Json("[1,2]")),
            JsonRpcResponse.Failure(null, new JsonRpcError(JsonRpcErrorCodes.ParseError, "Parse error")),
            JsonRpcResponse.Failure(7, new JsonRpcError(JsonRpcErrorCodes.InvalidRequest, "Invalid Request", Json("""{"why":"id"}"""))),
        ];

        foreach (var message in messages)
        {
            var written = await channel.WriteAsync(message);
            Assert.IsTrue(written.IsSuccess, written.ToString());
        }

        // The independent reader takes Content-Length bytes per frame: a length counted in characters would cut
        // the multi-byte message short and derail every frame after it.
        output.Position = 0;
        var frames = new List<string>();
        while (await ContentLengthFraming.ReadFrameAsync(output) is { } frame)
        {
            frames.Add(frame);
        }

        Assert.HasCount(8, frames);
        using (var changed = JsonDocument.Parse(frames[1]))
        {
            Assert.AreEqual("2.0", changed.RootElement.GetProperty("jsonrpc").GetString());
            Assert.AreEqual("textDocument/didChange", changed.RootElement.GetProperty("method").GetString());
            Assert.AreEqual("wörld 😀 日本語", changed.RootElement.GetProperty("params").GetProperty("text").GetString());
            Assert.IsFalse(changed.RootElement.TryGetProperty("id", out _));
        }

        frames.RemoveAt(1);
        string[] expected =
        [
            """{"jsonrpc":"2.0","id":1,"method":"textDocument/hover","params":{"line":3}}""",
            """{"jsonrpc":"2.0","method":"initialized"}""",
            """{"jsonrpc":"2.0","id":"a","method":"shutdown"}""",
            // LSP: a request without a result value is still answered with result null.
            """{"jsonrpc":"2.0","id":"a","result":null}""",
            """{"jsonrpc":"2.0","id":0,"result":[1,2]}""",
            // JSON-RPC section 5: the id is null when the request's id could not be read.
            """{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Parse error"}}""",
            """{"jsonrpc":"2.0","id":7,"error":{"code":-32600,"message":"Invalid Request","data":{"why":"id"}}}""",
        ];
        CollectionAssert.AreEqual(expected, frames);
    }

    [TestMethod]
    public async Task WriteThenRead_EachMessageKind_RoundTrips()
    {
        const string text = "wörld 😀 日本語 \"quoted\" \\ \n";
        using var wire = new MemoryStream();
        using var sender = new JsonRpcChannel(Stream.Null, wire);
        JsonRpcMessage[] messages =
        [
            new JsonRpcRequest(0, "initialize", Json("""{"processId":null,"rootUri":"file:///w/a.c"}""")),
            new JsonRpcRequest("id-ü", "workspace/executeCommand", Json("""[1,"two"]""")),
            new JsonRpcRequest(long.MaxValue, "shutdown"),
            new JsonRpcNotification("textDocument/didOpen", Json("""{"uri":"file:///w/a.c"}""")),
            new JsonRpcNotification("exit"),
            JsonRpcResponse.Success(0, Json("""{"capabilities":{}}""")),
            JsonRpcResponse.Success("id-ü"),
            JsonRpcResponse.Failure(2, new JsonRpcError(JsonRpcErrorCodes.MethodNotFound, "Method not found")),
            JsonRpcResponse.Failure(null, new JsonRpcError(JsonRpcErrorCodes.ParseError, "Parse error", Json("[1,2]"))),
            new JsonRpcNotification("textDocument/didChange", Json("""{"text":"wörld 😀 日本語 \"quoted\" \\ \n"}""")),
        ];
        foreach (var message in messages)
        {
            var written = await sender.WriteAsync(message);
            Assert.IsTrue(written.IsSuccess, written.ToString());
        }

        using var receiver = new JsonRpcChannel(new MemoryStream(wire.ToArray()), Stream.Null);
        var decoded = new List<string>();
        for (var i = 0; i < 9; i++)
        {
            decoded.Add(Describe(await receiver.ReadAsync()));
        }

        var changed = (await receiver.ReadAsync()).Message as JsonRpcNotification;
        var end = await receiver.ReadAsync();

        string[] expected =
        [
            """request 0 initialize {"processId":null,"rootUri":"file:///w/a.c"}""",
            """request "id-ü" workspace/executeCommand [1,"two"]""",
            "request 9223372036854775807 shutdown <none>",
            """notification textDocument/didOpen {"uri":"file:///w/a.c"}""",
            "notification exit <none>",
            """result 0 {"capabilities":{}}""",
            """result "id-ü" null""",
            "error 2 -32601 Method not found <none>",
            "error null -32700 Parse error [1,2]",
        ];
        CollectionAssert.AreEqual(expected, decoded);
        Assert.IsNotNull(changed);
        Assert.AreEqual("textDocument/didChange", changed.Method);
        Assert.AreEqual(text, changed.Params.GetProperty("text").GetString());
        Assert.AreEqual(JsonRpcReadStatus.EndOfStream, end.Status);
    }

    [TestMethod]
    public async Task WriteAsync_FromManyThreads_NeverInterleavesMessages()
    {
        const int count = 200;
        using var wire = new MemoryStream();
        using var sender = new JsonRpcChannel(Stream.Null, wire);

        // Different sizes, so a buffer shared without the gate would mix the tail of one message into another.
        var writes = Enumerable.Range(0, count)
            .Select(i => Task.Run(async () => await sender.WriteAsync(new JsonRpcRequest(i, "m", Json(Padded(i))))))
            .ToArray();
        var results = await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(60));

        using var receiver = new JsonRpcChannel(new MemoryStream(wire.ToArray()), Stream.Null);
        var decoded = new List<string>();
        for (var i = 0; i < count; i++)
        {
            decoded.Add(Describe(await receiver.ReadAsync()));
        }

        Assert.IsTrue(results.All(result => result.IsSuccess));
        CollectionAssert.AreEquivalent(Enumerable.Range(0, count).Select(i => $"request {i.ToString(CultureInfo.InvariantCulture)} m {Padded(i)}").ToList(), decoded);
        Assert.AreEqual(JsonRpcReadStatus.EndOfStream, (await receiver.ReadAsync()).Status);

        static string Padded(int i) => $"[\"{new string('x', i * 7)}\"]";
    }

    [TestMethod]
    public async Task WriteAsync_CancelledBeforeItStarts_WritesNothingAndTheChannelStaysUsable()
    {
        using var output = new MemoryStream();
        using var channel = new JsonRpcChannel(Stream.Null, output);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var cancelled = await channel.WriteAsync(new JsonRpcNotification("dropped"), cancellation.Token);
        var bytesAfterCancelledWrite = output.Length;
        var written = await channel.WriteAsync(new JsonRpcNotification("kept"));

        Assert.AreEqual(ErrorCodes.Cancelled, cancelled.Error?.Code);
        Assert.AreEqual(0L, bytesAfterCancelledWrite);
        Assert.IsTrue(written.IsSuccess, written.ToString());
        output.Position = 0;
        Assert.AreEqual("""{"jsonrpc":"2.0","method":"kept"}""", await ContentLengthFraming.ReadFrameAsync(output));
        Assert.IsNull(await ContentLengthFraming.ReadFrameAsync(output));
    }

    [TestMethod]
    public void Constructors_ParamsThatAreNotStructured_AreRefusedBeforeTheyReachTheWire()
    {
        // JSON-RPC 4.2: params is an Array or an Object; a peer would reject anything else as an invalid request.
        Assert.ThrowsExactly<ArgumentException>(() => new JsonRpcRequest(1, "m", Json("\"text\"")));
        Assert.ThrowsExactly<ArgumentException>(() => new JsonRpcNotification("m", Json("5")));
        Assert.ThrowsExactly<ArgumentException>(() => new JsonRpcNotification("m", Json("null")));
    }

    /// <summary>
    /// Frames <paramref name="content"/> followed by a valid notification, and asserts that the first is rejected
    /// with <paramref name="kind"/> while the second still decodes.
    /// </summary>
    private static async Task<JsonRpcDecodeFailure> AssertRejectedAsync(byte[] content, JsonRpcDecodeFailureKind kind)
    {
        using var wire = new MemoryStream();
        await wire.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {content.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n"));
        await wire.WriteAsync(content);
        await ContentLengthFraming.WriteFrameAsync(wire, """{"jsonrpc":"2.0","method":"next"}""");
        using var channel = new JsonRpcChannel(new MemoryStream(wire.ToArray()), Stream.Null);

        var rejected = await channel.ReadAsync();
        var next = await channel.ReadAsync();

        Assert.AreEqual(JsonRpcReadStatus.Invalid, rejected.Status, Describe(rejected));
        Assert.IsNotNull(rejected.Invalid);
        Assert.AreEqual(kind, rejected.Invalid.Kind, rejected.Invalid.Message);
        Assert.IsNull(rejected.Message);
        Assert.AreEqual("notification next <none>", Describe(next));
        return rejected.Invalid;
    }

    private static void AssertFailed(JsonRpcReadResult result, string code, string reason)
    {
        Assert.AreEqual(JsonRpcReadStatus.Failed, result.Status, Describe(result));
        Assert.IsNotNull(result.Error);
        Assert.AreEqual(code, result.Error.Code);
        Assert.AreEqual(reason, result.Error.Details?.GetValueOrDefault("reason"));
        Assert.IsNull(result.Message);
        Assert.IsNull(result.Invalid);
    }

    private static async Task<byte[]> FramesAsync(params string[] payloads)
    {
        using var wire = new MemoryStream();
        foreach (var payload in payloads)
        {
            await ContentLengthFraming.WriteFrameAsync(wire, payload);
        }

        return wire.ToArray();
    }

    private static async Task<List<string>> DecodeAsync(params string[] payloads)
    {
        using var channel = new JsonRpcChannel(new MemoryStream(await FramesAsync(payloads)), Stream.Null);
        var decoded = new List<string>();
        for (var i = 0; i < payloads.Length; i++)
        {
            decoded.Add(Describe(await channel.ReadAsync()));
        }

        return decoded;
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>One line per outcome, with JSON values as their exact text, so a mismatch shows the whole message.</summary>
    private static string Describe(JsonRpcReadResult result) => result.Status switch
    {
        JsonRpcReadStatus.Message => result.Message switch
        {
            JsonRpcRequest request => $"request {request.Id} {request.Method} {Raw(request.Params)}",
            JsonRpcNotification notification => $"notification {notification.Method} {Raw(notification.Params)}",
            JsonRpcResponse { Error: { } error } response => $"error {Id(response.Id)} {error.Code.ToString(CultureInfo.InvariantCulture)} {error.Message} {Raw(error.Data)}",
            JsonRpcResponse response => $"result {Id(response.Id)} {Raw(response.Result)}",
            _ => "message of an unknown kind",
        },
        JsonRpcReadStatus.Invalid => $"invalid {result.Invalid?.Kind}: {result.Invalid?.Message}",
        JsonRpcReadStatus.EndOfStream => "end of stream",
        _ => $"failed {result.Error}",
    };

    private static string Id(JsonRpcId? id) => id?.ToString() ?? "null";

    private static string Raw(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? "<none>" : value.GetRawText();

    /// <summary>A read-only stream that hands out at most <paramref name="chunkSize"/> bytes per read.</summary>
    private sealed class ChunkedStream(byte[] data, int chunkSize) : Stream
    {
        private int _position;

        public int ReadCalls { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            var count = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _position);
            data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
