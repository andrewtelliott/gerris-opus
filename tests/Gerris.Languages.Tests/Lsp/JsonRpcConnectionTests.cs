using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Gerris.Core.Results;
using Gerris.Languages.Lsp;
using Gerris.TestKit;
using Microsoft.Extensions.Time.Testing;

namespace Gerris.Languages.Tests.Lsp;

/// <summary>
/// G-113: JSON-RPC responses match requests by id in any order; cancel and timeout stop a request on both sides;
/// close resolves every pending request; server requests and notifications are answered and delivered in order.
/// </summary>
[TestClass]
public sealed class JsonRpcConnectionTests
{
    private static readonly TimeSpan Patience = FakeLanguageServer.Patience;

    [TestMethod]
    public async Task RequestAsync_ResponsesArriveOutOfOrder_EachCallerGetsItsOwnResult()
    {
        await using var session = Session.Start();
        var first = session.Connection.RequestAsync("textDocument/hover");
        var firstFrame = await session.Server.ReceiveAsync();
        var second = session.Connection.RequestAsync("textDocument/definition");
        var secondFrame = await session.Server.ReceiveAsync();

        await session.Server.RespondAsync(secondFrame, """{"from":"second"}""");
        await session.Server.RespondAsync(firstFrame, """{"from":"first"}""");

        Assert.AreEqual("first", (await first.WaitAsync(Patience)).Value.GetProperty("from").GetString());
        Assert.AreEqual("second", (await second.WaitAsync(Patience)).Value.GetProperty("from").GetString());
    }

    [TestMethod]
    public async Task RequestAsync_CancelledAfterWrite_ResolvesCancelledAndSendsCancelRequest()
    {
        await using var session = Session.Start();
        using var cancellation = new CancellationTokenSource();
        var pending = session.Connection.RequestAsync("textDocument/hover", cancellationToken: cancellation.Token);
        var request = await session.Server.ReceiveAsync();

        await cancellation.CancelAsync();

        var result = await pending.WaitAsync(Patience);
        Assert.AreEqual(ErrorCodes.Cancelled, result.Error!.Code);
        var cancel = await session.Server.ReceiveAsync();
        Assert.AreEqual("$/cancelRequest", cancel.Method);
        Assert.AreEqual(request.Id.GetInt64(), cancel.Params.GetProperty("id").GetInt64());
    }

    [TestMethod]
    public async Task RequestAsync_CancelledBeforeWrite_IsNeverWritten()
    {
        await using var session = Session.Start();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var pending = session.Connection.RequestAsync("textDocument/hover", cancellationToken: cancellation.Token);
        Assert.AreEqual(ErrorCodes.Cancelled, (await pending.WaitAsync(Patience)).Error!.Code);

        await session.Connection.NotifyAsync("probe");
        Assert.AreEqual("probe", (await session.Server.ReceiveAsync()).Method);
    }

    [TestMethod]
    public async Task RequestAsync_TimeoutElapses_ResolvesTimeoutAndSendsCancelRequest()
    {
        var time = new FakeTimeProvider();
        await using var session = Session.Start(time: time);
        var pending = session.Connection.RequestAsync("textDocument/hover", timeout: TimeSpan.FromSeconds(5));
        var request = await session.Server.ReceiveAsync();

        time.Advance(TimeSpan.FromSeconds(5));

        var result = await pending.WaitAsync(Patience);
        Assert.AreEqual(ErrorCodes.Timeout, result.Error!.Code);
        var cancel = await session.Server.ReceiveAsync();
        Assert.AreEqual("$/cancelRequest", cancel.Method);
        Assert.AreEqual(request.Id.GetInt64(), cancel.Params.GetProperty("id").GetInt64());
    }

    [TestMethod]
    public async Task RequestAsync_ResponseArrivesAfterCancel_IsIgnored()
    {
        await using var session = Session.Start();
        using var cancellation = new CancellationTokenSource();
        var pending = session.Connection.RequestAsync("textDocument/hover", cancellationToken: cancellation.Token);
        var late = await session.Server.ReceiveAsync();
        await cancellation.CancelAsync();
        Assert.AreEqual(ErrorCodes.Cancelled, (await pending.WaitAsync(Patience)).Error!.Code);
        Assert.AreEqual("$/cancelRequest", (await session.Server.ReceiveAsync()).Method);

        await session.Server.RespondAsync(late, """{"late":true}""");
        var next = session.Connection.RequestAsync("textDocument/definition");
        var nextFrame = await session.Server.ReceiveAsync();
        await session.Server.RespondAsync(nextFrame, """{"next":true}""");

        Assert.IsTrue((await next.WaitAsync(Patience)).Value.GetProperty("next").GetBoolean());
    }

    [TestMethod]
    [DataRow(-32601, ErrorCodes.Unsupported)]
    [DataRow(-32800, ErrorCodes.Cancelled)]
    [DataRow(-32603, ErrorCodes.ProviderFailure)]
    public async Task RequestAsync_ErrorResponse_MapsRpcCodeToOperationCode(int rpcCode, string expectedCode)
    {
        await using var session = Session.Start();
        var pending = session.Connection.RequestAsync("textDocument/hover");
        var request = await session.Server.ReceiveAsync();

        await session.Server.RespondErrorAsync(request, rpcCode, "server said no");

        var error = (await pending.WaitAsync(Patience)).Error!;
        Assert.AreEqual(expectedCode, error.Code);
        Assert.AreEqual("request_failed", error.Details!["reason"]);
        Assert.AreEqual(rpcCode.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Details["rpcCode"]);
        Assert.AreEqual("textDocument/hover", error.Details["method"]);
    }

    [TestMethod]
    public async Task RequestAsync_InvalidResponse_FailsThatRequestAsInvalidResponse()
    {
        await using var session = Session.Start();
        var pending = session.Connection.RequestAsync("textDocument/hover");
        await session.Server.ReceiveAsync();

        await session.Server.SendRawAsync("""{"jsonrpc":"2.0","id":1,"result":1,"error":{"code":1,"message":"both"}}""");

        var error = (await pending.WaitAsync(Patience)).Error!;
        Assert.AreEqual(ErrorCodes.ProviderFailure, error.Code);
        Assert.AreEqual("invalid_response", error.Details!["reason"]);
    }

    [TestMethod]
    public async Task RequestAsync_ServerEndsOutput_FailsEveryPendingRequestWithEndOfStreamCause()
    {
        await using var session = Session.Start();
        var first = session.Connection.RequestAsync("textDocument/hover");
        var second = session.Connection.RequestAsync("textDocument/definition");
        await session.Server.ReceiveAsync();
        await session.Server.ReceiveAsync();

        session.Server.Disconnect();

        foreach (var pending in new[] { first, second })
        {
            var error = (await pending.WaitAsync(Patience)).Error!;
            Assert.AreEqual(ErrorCodes.ProviderFailure, error.Code);
            Assert.AreEqual("disconnected", error.Details!["reason"]);
            Assert.AreEqual("end_of_stream", error.Details["cause"]);
        }

        Assert.AreEqual("end_of_stream", (await session.ClosedAsync).Details!["cause"]);
    }

    [TestMethod]
    public async Task RequestAsync_StreamAborts_FailsPendingRequestAsDisconnected()
    {
        await using var session = Session.Start();
        var pending = session.Connection.RequestAsync("textDocument/hover");
        await session.Server.ReceiveAsync();

        session.Server.Abort(new IOException("pipe broke"));

        var error = (await pending.WaitAsync(Patience)).Error!;
        Assert.AreEqual(ErrorCodes.ProviderFailure, error.Code);
        Assert.AreEqual("disconnected", error.Details!["reason"]);
    }

    [TestMethod]
    public async Task DisposeAsync_WithPendingRequest_FailsItAsCancelledWithClosedCause()
    {
        var session = Session.Start();
        var pending = session.Connection.RequestAsync("textDocument/hover");
        await session.Server.ReceiveAsync();

        await session.Connection.DisposeAsync();

        var error = (await pending.WaitAsync(Patience)).Error!;
        Assert.AreEqual(ErrorCodes.Cancelled, error.Code);
        Assert.AreEqual("closed", error.Details!["cause"]);
    }

    [TestMethod]
    public async Task NotifyAsync_AfterClose_FailsWithoutWriting()
    {
        await using var session = Session.Start();
        session.Server.Disconnect();
        await session.ClosedAsync;

        var result = await session.Connection.NotifyAsync("probe");

        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.AreEqual("disconnected", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task ServerRequest_HandlerRegistered_RepliesWithHandlerResult()
    {
        var handlers = new Dictionary<string, Func<JsonElement, OperationResult<JsonElement>>>
        {
            ["workspace/configuration"] = _ => OperationResult<JsonElement>.Success(ParseJson("[true]")),
        };
        await using var session = Session.Start(handlers);

        var id = await session.Server.RequestAsync("workspace/configuration", """{"items":[]}""");

        var reply = await session.Server.ReceiveAsync();
        Assert.AreEqual(id, reply.Id.GetInt64());
        Assert.IsTrue(reply.Result[0].GetBoolean());
    }

    [TestMethod]
    public async Task ServerRequest_NoHandler_RepliesMethodNotFound()
    {
        await using var session = Session.Start();

        var id = await session.Server.RequestAsync("window/workDoneProgress/create");

        var reply = await session.Server.ReceiveAsync();
        Assert.AreEqual(id, reply.Id.GetInt64());
        Assert.AreEqual(JsonRpcErrorCodes.MethodNotFound, reply.Error.GetProperty("code").GetInt32());
    }

    [TestMethod]
    public async Task ServerRequest_HandlerThrows_RepliesInternalErrorAndReadingContinues()
    {
        var handlers = new Dictionary<string, Func<JsonElement, OperationResult<JsonElement>>>
        {
            ["workspace/applyEdit"] = _ => throw new InvalidOperationException("handler failed"),
        };
        await using var session = Session.Start(handlers);

        var id = await session.Server.RequestAsync("workspace/applyEdit");

        var reply = await session.Server.ReceiveAsync();
        Assert.AreEqual(id, reply.Id.GetInt64());
        Assert.AreEqual(JsonRpcErrorCodes.InternalError, reply.Error.GetProperty("code").GetInt32());
        await session.Server.NotifyAsync("after");
        Assert.AreEqual("after", (await session.NextNotificationAsync()).Method);
    }

    [TestMethod]
    public async Task Notifications_Sent_DeliveredInArrivalOrder()
    {
        await using var session = Session.Start();

        await session.Server.NotifyAsync("first");
        await session.Server.NotifyAsync("second");
        await session.Server.NotifyAsync("third");

        Assert.AreEqual("first", (await session.NextNotificationAsync()).Method);
        Assert.AreEqual("second", (await session.NextNotificationAsync()).Method);
        Assert.AreEqual("third", (await session.NextNotificationAsync()).Method);
    }

    [TestMethod]
    public async Task Notifications_HandlerThrows_ReportsFaultAndKeepsReading()
    {
        await using var session = Session.Start(throwOnMethod: "boom");

        await session.Server.NotifyAsync("boom");
        await session.Server.NotifyAsync("after");

        Assert.AreEqual("after", (await session.NextNotificationAsync()).Method);
        Assert.IsTrue(session.Faults.TryDequeue(out var fault));
        Assert.AreEqual(ErrorCodes.Internal, fault.Code);
    }

    [TestMethod]
    public async Task Invalid_RequestWithId_RepliesInvalidRequestWithSameId()
    {
        await using var session = Session.Start();

        await session.Server.SendRawAsync("""{"jsonrpc":"2.0","id":7,"method":5}""");

        var reply = await session.Server.ReceiveAsync();
        Assert.AreEqual(7, reply.Id.GetInt32());
        Assert.AreEqual(JsonRpcErrorCodes.InvalidRequest, reply.Error.GetProperty("code").GetInt32());
    }

    [TestMethod]
    public async Task NotifyAsync_CancelledWhileWriting_IsStillWrittenAndKeepsConnectionOpen()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = Session.Start(wrapOutput: output => new GatedStream(output, entered, release.Task));
        using var cancellation = new CancellationTokenSource();
        var notify = session.Connection.NotifyAsync("textDocument/didChange", default, cancellation.Token);
        await entered.Task.WaitAsync(Patience);

        await cancellation.CancelAsync();
        release.SetResult(true);

        Assert.IsTrue((await notify.WaitAsync(Patience)).IsSuccess);
        Assert.AreEqual("textDocument/didChange", (await session.Server.ReceiveAsync()).Method);
        Assert.IsNull(session.Connection.CloseReason);
        var hover = session.Connection.RequestAsync("textDocument/hover");
        var hoverFrame = await session.Server.ReceiveAsync();
        await session.Server.RespondAsync(hoverFrame, "{}");
        Assert.IsTrue((await hover.WaitAsync(Patience)).IsSuccess);
    }

    [TestMethod]
    public async Task NotifyAsync_CancelledWhileQueuedBehindBlockedWrite_IsNeverWrittenAndKeepsConnectionOpen()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = Session.Start(wrapOutput: output => new GatedStream(output, entered, release.Task));
        var hover = session.Connection.RequestAsync("textDocument/hover");
        await entered.Task.WaitAsync(Patience);
        using var cancellation = new CancellationTokenSource();
        var notify = session.Connection.NotifyAsync("textDocument/didChange", default, cancellation.Token);

        await cancellation.CancelAsync();

        Assert.AreEqual(ErrorCodes.Cancelled, (await notify.WaitAsync(Patience)).Error!.Code);
        release.SetResult(true);
        var hoverFrame = await session.Server.ReceiveAsync();
        Assert.AreEqual("textDocument/hover", hoverFrame.Method);
        await session.Server.RespondAsync(hoverFrame, "{}");
        Assert.IsTrue((await hover.WaitAsync(Patience)).IsSuccess);
        Assert.IsNull(session.Connection.CloseReason);
        var next = session.Connection.RequestAsync("textDocument/definition");
        var nextFrame = await session.Server.ReceiveAsync();
        Assert.AreEqual("textDocument/definition", nextFrame.Method);
        await session.Server.RespondAsync(nextFrame, "{}");
        Assert.IsTrue((await next.WaitAsync(Patience)).IsSuccess);
    }

    /// <summary>Holds every write until <paramref name="release"/> completes, and reports when a write reaches it.</summary>
    private sealed class GatedStream(Stream inner, TaskCompletionSource<bool> entered, Task<bool> release) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult(true);
            await release.WaitAsync(cancellationToken);
            await inner.WriteAsync(buffer, cancellationToken);
        }
    }

    private static JsonElement ParseJson(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>A connection on an in-memory pair, with the server end scripted by <see cref="FakeLanguageServer"/>.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly Channel<JsonRpcNotification> _notifications = Channel.CreateUnbounded<JsonRpcNotification>();
        private readonly TaskCompletionSource<OperationError> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Session(FakeLanguageServer server, JsonRpcConnection connection, ConcurrentQueue<OperationError> faults)
        {
            Server = server;
            Connection = connection;
            Faults = faults;
        }

        public FakeLanguageServer Server { get; }

        public JsonRpcConnection Connection { get; }

        public ConcurrentQueue<OperationError> Faults { get; }

        public Task<OperationError> ClosedAsync => _closed.Task.WaitAsync(Patience);

        public static Session Start(
            IReadOnlyDictionary<string, Func<JsonElement, OperationResult<JsonElement>>>? handlers = null,
            TimeProvider? time = null,
            string? throwOnMethod = null,
            Func<Stream, Stream>? wrapOutput = null)
        {
            var (client, server) = InMemoryTransport.CreatePair();
            var output = wrapOutput is null ? client.Output : wrapOutput(client.Output);
            var faults = new ConcurrentQueue<OperationError>();
            Session? session = null;
            var connection = new JsonRpcConnection(
                client.Input,
                output,
                notification =>
                {
                    if (notification.Method == throwOnMethod)
                    {
                        throw new InvalidOperationException("notification handler failed");
                    }

                    session!._notifications.Writer.TryWrite(notification);
                },
                handlers ?? new Dictionary<string, Func<JsonElement, OperationResult<JsonElement>>>(),
                reason => session!._closed.TrySetResult(reason),
                faults.Enqueue,
                time);
            session = new Session(new FakeLanguageServer(server), connection, faults);
            connection.Start();
            return session;
        }

        public async Task<JsonRpcNotification> NextNotificationAsync()
        {
            using var cancellation = new CancellationTokenSource(Patience);
            return await _notifications.Reader.ReadAsync(cancellation.Token);
        }

        public async ValueTask DisposeAsync() => await Connection.DisposeAsync();
    }
}
