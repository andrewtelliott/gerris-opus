using System.Globalization;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Platform.Protocol;

namespace Gerris.Languages.Lsp;

/// <summary>
/// One JSON-RPC 2.0 peer over a pair of streams: correlates requests with their responses by id, delivers
/// notifications and answers server requests. Framing and encoding are delegated to <see cref="JsonRpcChannel"/>.
/// <para>
/// Responses are matched to pending requests by numeric id, in any order. A request ends when its response arrives,
/// when its cancellation token is cancelled (<c>cancelled</c>), when its timeout elapses (<c>timeout</c>), or when
/// the connection closes (<c>provider_failure</c> with details <c>reason=disconnected</c> and <c>cause</c>). Cancel
/// and timeout send <c>$/cancelRequest</c> (LSP 3.17 "Cancellation Support") if the request was already written.
/// A response that arrives after its request ended is dropped.
/// </para>
/// <para>
/// Server requests are answered on the read loop with the result of the registered handler, <c>MethodNotFound</c>
/// when none is registered, or <c>InternalError</c> when the handler throws. Notifications are delivered on the read
/// loop in arrival order. A notification handler that throws is reported to <c>onFault</c> and reading continues.
/// Handlers therefore must not block.
/// </para>
/// <para>
/// A framing or read failure, end of stream, or failed write closes the connection once: every pending request
/// fails with the close reason, and <c>onClosed</c> receives that reason. Writes are serialized in call order, and a
/// request whose cancellation or timeout fired before its write started is never written.
/// </para>
/// </summary>
internal sealed class JsonRpcConnection : IAsyncDisposable
{
    /// <summary>LSP 3.17 "Cancellation Support": the request was cancelled by the client.</summary>
    internal const int RequestCancelled = -32800;

    private readonly JsonRpcChannel _channel;
    private readonly Action<JsonRpcNotification> _onNotification;
    private readonly IReadOnlyDictionary<string, Func<JsonElement, OperationResult<JsonElement>>> _requestHandlers;
    private readonly Action<OperationError> _onClosed;
    private readonly Action<OperationError>? _onFault;
    private readonly TimeProvider _time;
    private readonly Dictionary<long, PendingRequest> _pending = [];
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Task _readLoop = Task.CompletedTask;
    private long _nextId;
    private OperationError? _closeReason;

    /// <summary>
    /// Creates a connection over <paramref name="input"/> and <paramref name="output"/>, which it owns through its
    /// channel. Call <see cref="Start"/> to begin reading.
    /// </summary>
    /// <param name="onNotification">Receives every notification from the server, in order.</param>
    /// <param name="requestHandlers">Answers server requests by method name.</param>
    /// <param name="onClosed">Called once, with the reason, when the connection closes.</param>
    /// <param name="onFault">Receives the exception of a notification handler that threw; null skips the report.</param>
    /// <param name="time">Clock for request timeouts; null uses the system clock.</param>
    /// <param name="limits">Framing size bounds; null uses the defaults.</param>
    public JsonRpcConnection(
        Stream input,
        Stream output,
        Action<JsonRpcNotification> onNotification,
        IReadOnlyDictionary<string, Func<JsonElement, OperationResult<JsonElement>>> requestHandlers,
        Action<OperationError> onClosed,
        Action<OperationError>? onFault = null,
        TimeProvider? time = null,
        FramingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(onNotification);
        ArgumentNullException.ThrowIfNull(requestHandlers);
        ArgumentNullException.ThrowIfNull(onClosed);
        _channel = new JsonRpcChannel(input, output, limits);
        _onNotification = onNotification;
        _requestHandlers = requestHandlers;
        _onClosed = onClosed;
        _onFault = onFault;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Why the connection closed; null while it is open.</summary>
    public OperationError? CloseReason
    {
        get
        {
            lock (_pending)
            {
                return _closeReason;
            }
        }
    }

    /// <summary>Starts the read loop. Call once.</summary>
    /// <summary>Requests sent or queued and not yet answered, failed or cancelled.</summary>
    internal int PendingRequests
    {
        get
        {
            lock (_pending)
            {
                return _pending.Count;
            }
        }
    }

    public void Start() => _readLoop = Task.Run(ReadLoopAsync);

    /// <summary>
    /// Sends a request and waits for its response.
    /// </summary>
    /// <param name="method">The LSP method name.</param>
    /// <param name="parameters">The params member; <c>default</c> omits it.</param>
    /// <param name="timeout">Largest wait for the response, measured from the call; null waits for the response, cancellation or close.</param>
    /// <param name="cancellationToken">Ends the wait with <c>cancelled</c> and sends <c>$/cancelRequest</c>.</param>
    /// <returns>The response result, or a failure: <c>cancelled</c>, <c>timeout</c>, <c>unsupported</c> (the server does not
    /// implement the method), <c>provider_failure</c> (other JSON-RPC error, invalid response, or close).</returns>
    public Task<OperationResult<JsonElement>> RequestAsync(string method, JsonElement parameters = default, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        var pending = new PendingRequest(method);
        lock (_pending)
        {
            if (_closeReason is { } closed)
            {
                return Task.FromResult(OperationResult<JsonElement>.Failure(closed));
            }

            pending.Id = ++_nextId;
            _pending.Add(pending.Id, pending);
        }

        if (cancellationToken.CanBeCanceled)
        {
            pending.Registration = cancellationToken.UnsafeRegister(
                _ => Abandon(pending, new OperationError(ErrorCodes.Cancelled, $"The request '{method}' was cancelled.", new Dictionary<string, string> { ["reason"] = "cancelled", ["method"] = method })),
                null);
        }

        if (timeout is { } limit)
        {
            pending.Timer = _time.CreateTimer(
                _ => Abandon(pending, new OperationError(ErrorCodes.Timeout, $"The language server did not answer '{method}' within {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.", new Dictionary<string, string> { ["reason"] = "timeout", ["method"] = method })),
                null,
                limit,
                Timeout.InfiniteTimeSpan);
        }

        _ = SendAsync(pending, new JsonRpcRequest(pending.Id, method, parameters), _lifetime.Token);
        return pending.Completion.Task;
    }

    /// <summary>Sends a notification. Resolves when it has been written, or fails if the connection is closed or the write fails.</summary>
    public async Task<OperationResult<Unit>> NotifyAsync(string method, JsonElement parameters = default, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (CloseReason is { } closed)
        {
            return OperationResult<Unit>.Failure(closed);
        }

        return await SendAsync(null, new JsonRpcNotification(method, parameters), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => CloseAsync("closed");

    /// <summary>Closes the connection; pending requests fail with <c>reason=disconnected</c> and this <paramref name="cause"/>.</summary>
    internal async ValueTask CloseAsync(string cause)
    {
        Close(new OperationError(ErrorCodes.Cancelled, "The language server connection was closed.", new Dictionary<string, string> { ["reason"] = "disconnected", ["cause"] = cause }));
        await _readLoop.ConfigureAwait(false);
        _channel.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        while (true)
        {
            var read = await _channel.ReadAsync(_lifetime.Token).ConfigureAwait(false);
            switch (read.Status)
            {
                case JsonRpcReadStatus.Message:
                    Dispatch(read.Message!);
                    break;
                case JsonRpcReadStatus.Invalid:
                    Reject(read.Invalid!);
                    break;
                case JsonRpcReadStatus.EndOfStream:
                    Close(new OperationError(ErrorCodes.ProviderFailure, "The language server closed its output.", new Dictionary<string, string> { ["reason"] = "disconnected", ["cause"] = "end_of_stream" }));
                    return;
                default:
                    Close(new OperationError(ErrorCodes.ProviderFailure, read.Error!.Message, new Dictionary<string, string> { ["reason"] = "disconnected", ["cause"] = read.Error.Code }));
                    return;
            }
        }
    }

    private void Dispatch(JsonRpcMessage message)
    {
        switch (message)
        {
            case JsonRpcResponse response:
                Answer(response);
                break;
            case JsonRpcRequest request:
                AnswerServerRequest(request);
                break;
            case JsonRpcNotification notification:
                try
                {
                    _onNotification(notification);
                }
                catch (Exception exception)
                {
                    // A notification handler is application code; its failure must not stop the read loop.
                    _onFault?.Invoke(OperationError.FromException(exception));
                }

                break;
        }
    }

    private void Answer(JsonRpcResponse response)
    {
        if (response.Id is not { Text: null } id)
        {
            return;
        }

        PendingRequest? pending;
        lock (_pending)
        {
            if (!_pending.Remove(id.Number, out pending))
            {
                return;
            }
        }

        Complete(pending, response.Error is { } error
            ? OperationResult<JsonElement>.Failure(FromRpcError(pending.Method, error))
            : OperationResult<JsonElement>.Success(response.Result));
    }

    private void AnswerServerRequest(JsonRpcRequest request)
    {
        JsonRpcResponse reply;
        if (!_requestHandlers.TryGetValue(request.Method, out var handler))
        {
            reply = JsonRpcResponse.Failure(request.Id, new JsonRpcError(JsonRpcErrorCodes.MethodNotFound, $"Method not found: {request.Method}"));
        }
        else
        {
            OperationResult<JsonElement> result;
            try
            {
                result = handler(request.Params);
            }
            catch (Exception exception)
            {
                // A server-request handler is application code; its failure is answered, not propagated.
                result = OperationResult<JsonElement>.Failure(OperationError.FromException(exception));
            }

            reply = result.IsSuccess
                ? JsonRpcResponse.Success(request.Id, result.Value)
                : JsonRpcResponse.Failure(request.Id, new JsonRpcError(JsonRpcErrorCodes.InternalError, result.Error!.Message));
        }

        _ = SendAsync(null, reply, _lifetime.Token);
    }

    private void Reject(JsonRpcDecodeFailure failure)
    {
        if (failure.ReplyCode is { } code)
        {
            _ = SendAsync(null, JsonRpcResponse.Failure(failure.Id, new JsonRpcError(code, failure.Message)), _lifetime.Token);
            return;
        }

        // A malformed response ends the request it answers, so the caller does not wait for a timeout.
        if (failure.Id is { Text: null } id)
        {
            PendingRequest? pending;
            lock (_pending)
            {
                if (!_pending.Remove(id.Number, out pending))
                {
                    return;
                }
            }

            Complete(pending, OperationResult<JsonElement>.Failure(new OperationError(ErrorCodes.ProviderFailure, $"The language server sent an invalid response to '{pending.Method}'.", new Dictionary<string, string>
            {
                ["reason"] = "invalid_response",
                ["method"] = pending.Method,
            })));
        }
    }

    /// <summary>Ends a pending request from the caller's side (cancel or timeout) and asks the server to stop it.</summary>
    private void Abandon(PendingRequest pending, OperationError error)
    {
        bool sent;
        lock (_pending)
        {
            if (!_pending.Remove(pending.Id))
            {
                return;
            }

            sent = pending.Sent;
        }

        Complete(pending, OperationResult<JsonElement>.Failure(error));
        if (sent)
        {
            _ = SendAsync(null, new CancelRequest(pending.Id), _lifetime.Token);
        }
    }

    private void Close(OperationError reason)
    {
        List<PendingRequest> abandoned;
        lock (_pending)
        {
            if (_closeReason is not null)
            {
                return;
            }

            _closeReason = reason;
            abandoned = [.. _pending.Values];
            _pending.Clear();
        }

        _lifetime.Cancel();
        foreach (var pending in abandoned)
        {
            Complete(pending, OperationResult<JsonElement>.Failure(reason));
        }

        _onClosed(reason);
    }

    private async Task<OperationResult<Unit>> SendAsync(PendingRequest? pending, JsonRpcMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResult<Unit>.Failure(new OperationError(ErrorCodes.Cancelled, "The message was not sent.", new Dictionary<string, string> { ["reason"] = "cancelled" }));
        }

        try
        {
            if (pending is not null)
            {
                lock (_pending)
                {
                    if (!_pending.ContainsKey(pending.Id))
                    {
                        return OperationResult<Unit>.Failure(new OperationError(ErrorCodes.Cancelled, "The request ended before it was sent.", new Dictionary<string, string> { ["reason"] = "cancelled" }));
                    }

                    pending.Sent = true;
                }
            }

            // Once writing starts, only the connection's lifetime may stop it; a cancelled caller must not close the session.
            var written = await _channel.WriteAsync(message, _lifetime.Token).ConfigureAwait(false);
            if (!written.IsSuccess)
            {
                Close(written.Error!);
            }

            return written;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private static void Complete(PendingRequest pending, OperationResult<JsonElement> result)
    {
        pending.Registration.Dispose();
        pending.Timer?.Dispose();
        pending.Completion.TrySetResult(result);
    }

    private static OperationError FromRpcError(string method, JsonRpcError error)
    {
        var code = error.Code switch
        {
            RequestCancelled => ErrorCodes.Cancelled,
            JsonRpcErrorCodes.MethodNotFound => ErrorCodes.Unsupported,
            _ => ErrorCodes.ProviderFailure,
        };
        return new OperationError(code, error.Message, new Dictionary<string, string>
        {
            ["reason"] = "request_failed",
            ["method"] = method,
            ["rpcCode"] = error.Code.ToString(CultureInfo.InvariantCulture),
        });
    }

    private sealed class PendingRequest(string method)
    {
        public string Method { get; } = method;

        public long Id { get; set; }

        /// <summary>True once the write has started; only then is <c>$/cancelRequest</c> sent.</summary>
        public bool Sent { get; set; }

        public TaskCompletionSource<OperationResult<JsonElement>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenRegistration Registration { get; set; }

        public ITimer? Timer { get; set; }
    }

    /// <summary>LSP 3.17 <c>$/cancelRequest</c>: <c>params.id</c> names the request to stop.</summary>
    private sealed class CancelRequest(long id) : JsonRpcMessage
    {
        public override void WriteTo(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WriteString("method"u8, "$/cancelRequest"u8);
            writer.WriteStartObject("params"u8);
            writer.WriteNumber("id"u8, id);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
    }
}
