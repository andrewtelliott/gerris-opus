using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;
using Gerris.Platform.Protocol;

namespace Gerris.Debugging.Protocol;

/// <summary>A DAP event: its <c>event</c> name and <c>body</c> (<see cref="JsonValueKind.Undefined"/> when absent).</summary>
public readonly record struct DapEvent(string Event, JsonElement Body);

/// <summary>
/// One client connection to a debug adapter (DAP 1.71 base protocol: ProtocolMessage, Request, Response, Event,
/// ErrorResponse, Cancel). Assigns <c>seq</c> 1, 2, 3… in wire order to everything the client sends, matches each
/// response to its request by <c>request_seq</c>, and delivers events in arrival order.
/// <para>
/// A single read loop handles every incoming message. Events and <c>onResponse</c> hooks run on it, in arrival
/// order, so state derived from them never sees a later message first; they must not block. The loop never waits
/// for a write, so a stalled adapter cannot deadlock the client.
/// </para>
/// <para>
/// Every request resolves: with the adapter's response, or <c>timeout</c>/<c>cancelled</c> when the caller gives
/// up, or the close reason when the connection ends. Close reasons carry details <c>reason=disconnected</c> and a
/// <c>cause</c>; the code is <c>provider_failure</c>, or <c>cancelled</c> when this side closed the connection.
/// The streams are not owned.
/// </para>
/// </summary>
internal sealed class DapConnection : IAsyncDisposable
{
    private readonly FramedMessageReader _reader;
    private readonly FramedMessageWriter _writer;
    private readonly Action<DapEvent> _onEvent;
    private readonly Action<OperationError> _onClosed;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _closed;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ArrayBufferWriter<byte> _sendBuffer = new(512);
    private readonly Utf8JsonWriter _sendJson;
    private readonly Dictionary<int, PendingRequest> _pending = [];
    private readonly Func<RunInTerminalRequest, OperationResult<int>>? _runInTerminal;
    private OperationError? _closeReason;
    private Task _loop = Task.CompletedTask;
    private int _seq;

    public DapConnection(
        Stream input,
        Stream output,
        Action<DapEvent> onEvent,
        Action<OperationError> onClosed,
        TimeProvider? time = null,
        FramingLimits? limits = null,
        Func<RunInTerminalRequest, OperationResult<int>>? runInTerminal = null)
    {
        _reader = new FramedMessageReader(input, limits);
        _runInTerminal = runInTerminal;
        _writer = new FramedMessageWriter(output);
        _onEvent = onEvent;
        _onClosed = onClosed;
        _time = time ?? TimeProvider.System;
        _sendJson = new Utf8JsonWriter(_sendBuffer, DapJson.WriterOptions);
        _closed = _lifetime.Token;
    }

    /// <summary>
    /// Set once the adapter reports <c>supportsCancelRequest</c>: a request the caller gives up on is then followed
    /// by a <c>cancel</c> request (a hint; the abandoned request has already resolved locally).
    /// </summary>
    public bool CancelRequestSupported { get; set; }

    /// <summary>Why the connection ended, or null while it is open.</summary>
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

    /// <summary>Starts reading. Call once, after the owner is ready to receive events.</summary>
    public void Start() => _loop = Task.Run(ReadLoopAsync);

    /// <summary>Sends a request whose arguments are already JSON; <c>default</c> omits <c>arguments</c>.</summary>
    public Task<OperationResult<JsonElement>> RequestAsync(
        string command,
        JsonElement arguments = default,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        Action<OperationResult<JsonElement>>? onResponse = null) =>
        RequestAsync(command, arguments, arguments.ValueKind == JsonValueKind.Undefined ? null : DapJsonContext.Default.JsonElement, timeout, cancellationToken, onResponse);

    /// <summary>
    /// Sends a request and resolves with the response <c>body</c> or a structured error.
    /// <paramref name="onResponse"/> runs on the read loop when the adapter's response arrives, before any later
    /// message is handled, even if the caller has stopped waiting by then.
    /// </summary>
    public async Task<OperationResult<JsonElement>> RequestAsync<TArguments>(
        string command,
        TArguments arguments,
        JsonTypeInfo<TArguments>? argumentsType,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        Action<OperationResult<JsonElement>>? onResponse = null)
    {
        var pending = new PendingRequest(command, onResponse);
        using var cancellation = cancellationToken.UnsafeRegister(
            _ => Abandon(pending, new OperationError(ErrorCodes.Cancelled, $"The '{command}' request was cancelled.")), null);
        using var timer = timeout is { } limit
            ? _time.CreateTimer(
                _ => Abandon(pending, new OperationError(ErrorCodes.Timeout, $"The debug adapter did not answer '{command}' within {limit.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s.")),
                null, limit, Timeout.InfiniteTimeSpan)
            : null;

        // Not awaited: a write stalled by an adapter that stopped reading must not outlive the caller's timeout.
        _ = SendAsync(pending, json =>
        {
            json.WriteString("type", "request");
            json.WriteString("command", command);
            if (argumentsType is not null)
            {
                json.WritePropertyName("arguments");
                JsonSerializer.Serialize(json, arguments, argumentsType);
            }
        });
        return await pending.Completion.Task.ConfigureAwait(false);
    }

    /// <summary>Closes the connection from this side: pending requests resolve as <c>cancelled</c> and reading stops.</summary>
    public async ValueTask DisposeAsync()
    {
        Close(ErrorCodes.Cancelled, "closed", "The debug adapter connection was closed.");
        await _loop.ConfigureAwait(false);
        _reader.Dispose();
        _lifetime.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var frame = await _reader.ReadAsync(_closed).ConfigureAwait(false);
                if (frame.Status == FrameReadStatus.EndOfStream)
                {
                    Close(ErrorCodes.ProviderFailure, "end_of_stream", "The debug adapter closed the connection.");
                    return;
                }

                if (frame.Status == FrameReadStatus.Failed)
                {
                    var error = frame.Error!;
                    Close(ErrorCodes.ProviderFailure, error.Details?.GetValueOrDefault("reason") ?? error.Code, error.Message);
                    return;
                }

                if (Dispatch(frame.Payload.Span) is { } violation)
                {
                    Close(ErrorCodes.ProviderFailure, "malformed_message", violation);
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            // A handler failed. Ending the connection resolves every waiter instead of leaving them hanging.
            Close(ErrorCodes.Internal, "handler_failed", OperationError.FromException(exception).Message);
        }
        finally
        {
            _reader.Dispose();
        }
    }

    /// <summary>Handles one message; returns a description when it violates the base protocol.</summary>
    private string? Dispatch(ReadOnlySpan<byte> payload)
    {
        string? type = null;
        string? command = null;
        string? eventName = null;
        string? message = null;
        int? seq = null;
        int? requestSeq = null;
        bool? success = null;
        JsonElement body = default;
        JsonElement arguments = default;
        try
        {
            var reader = new Utf8JsonReader(payload);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return "A protocol message must be a JSON object.";
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("type"u8))
                {
                    type = ReadString(ref reader, "type");
                }
                else if (reader.ValueTextEquals("seq"u8))
                {
                    seq = ReadInteger(ref reader, "seq");
                }
                else if (reader.ValueTextEquals("request_seq"u8))
                {
                    requestSeq = ReadInteger(ref reader, "request_seq");
                }
                else if (reader.ValueTextEquals("success"u8))
                {
                    reader.Read();
                    success = reader.TokenType switch
                    {
                        JsonTokenType.True => true,
                        JsonTokenType.False => false,
                        _ => throw new JsonException("'success' must be a boolean."),
                    };
                }
                else if (reader.ValueTextEquals("command"u8))
                {
                    command = ReadString(ref reader, "command");
                }
                else if (reader.ValueTextEquals("event"u8))
                {
                    eventName = ReadString(ref reader, "event");
                }
                else if (reader.ValueTextEquals("message"u8))
                {
                    message = ReadString(ref reader, "message");
                }
                else if (reader.ValueTextEquals("body"u8))
                {
                    reader.Read();
                    body = JsonElement.ParseValue(ref reader);
                }
                else if (reader.ValueTextEquals("arguments"u8))
                {
                    reader.Read();
                    arguments = JsonElement.ParseValue(ref reader);
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            // Anything but whitespace after the message object is a framing or encoding error.
            reader.Read();
        }
        catch (JsonException exception)
        {
            return $"A protocol message is not valid JSON for the Debug Adapter Protocol: {exception.Message}";
        }

        // `seq` of responses and events is not checked: real adapters deviate (lldb-dap sends seq 0) and the
        // client never uses it. Unknown message types are ignored; the specification leaves the set open.
        switch (type)
        {
            case "response":
                if (requestSeq is not { } answered || success is not { } succeeded)
                {
                    return "A response must have 'request_seq' and 'success'.";
                }

                PendingRequest? pending;
                lock (_pending)
                {
                    _pending.Remove(answered, out pending);
                }

                if (pending is not null)
                {
                    var result = succeeded
                        ? OperationResult.Success(body)
                        : OperationResult<JsonElement>.Failure(DapErrors.FromResponse(pending.Command, message, body));
                    pending.OnResponse?.Invoke(result);
                    pending.Completion.TrySetResult(result);
                }

                return null;

            case "event":
                if (eventName is null)
                {
                    return "An event must have 'event'.";
                }

                _onEvent(new DapEvent(eventName, body));
                return null;

            case "request":
                if (seq is not { } reverseSeq || command is null)
                {
                    return "A request must have 'seq' and 'command'.";
                }

                if (command == "runInTerminal" && _runInTerminal is not null)
                {
                    AnswerRunInTerminal(reverseSeq, arguments);
                    return null;
                }

                // Reverse requests (runInTerminal without a handler, startDebugging) are answered as unsupported so
                // the adapter is not left waiting; the client announces only the reverse requests it handles.
                _ = SendAsync(null, json =>
                {
                    json.WriteString("type", "response");
                    json.WriteNumber("request_seq", reverseSeq);
                    json.WriteBoolean("success", false);
                    json.WriteString("command", command);
                    json.WriteString("message", "notSupported");
                    json.WriteStartObject("body");
                    json.WriteStartObject("error");
                    json.WriteNumber("id", 1);
                    json.WriteString("format", "The client does not support the '{command}' request.");
                    json.WriteStartObject("variables");
                    json.WriteString("command", command);
                    json.WriteEndObject();
                    json.WriteEndObject();
                    json.WriteEndObject();
                });
                return null;

            case null:
                return "A protocol message must have 'type'.";

            default:
                return null;
        }
    }

    /// <summary>
    /// Answers a <c>runInTerminal</c> reverse request through the injected handler. A malformed request or a refusal is
    /// a DAP error response; the connection keeps running.
    /// </summary>
    private void AnswerRunInTerminal(int requestSeq, JsonElement arguments)
    {
        var parsed = ParseRunInTerminal(arguments);
        var launched = parsed.IsSuccess ? _runInTerminal!(parsed.Value) : OperationResult<int>.Failure(parsed.Error);
        _ = SendAsync(null, json =>
        {
            json.WriteString("type", "response");
            json.WriteNumber("request_seq", requestSeq);
            json.WriteBoolean("success", launched.IsSuccess);
            json.WriteString("command", "runInTerminal");
            if (launched.IsSuccess)
            {
                json.WriteStartObject("body");
                json.WriteNumber("processId", launched.Value);
                json.WriteEndObject();
                return;
            }

            json.WriteString("message", launched.Error.Code);
            json.WriteStartObject("body");
            json.WriteStartObject("error");
            json.WriteNumber("id", 1);
            json.WriteString("format", "runInTerminal refused: {reason}");
            json.WriteStartObject("variables");
            json.WriteString("reason", launched.Error.Message);
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        });
    }

    private const int MaxRunInTerminalItems = 512;

    /// <summary>Parses a <c>runInTerminal</c> request's arguments; the argv vector and environment are bounded.</summary>
    private static OperationResult<RunInTerminalRequest> ParseRunInTerminal(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return InvalidRunInTerminal("arguments must be an object.");
        }

        if (!arguments.TryGetProperty("cwd", out var cwd) || cwd.ValueKind != JsonValueKind.String)
        {
            return InvalidRunInTerminal("cwd must be a string.");
        }

        if (!arguments.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array
            || args.GetArrayLength() is 0 or > MaxRunInTerminalItems)
        {
            return InvalidRunInTerminal("args must be a non-empty array of strings.");
        }

        var argv = new List<string>(args.GetArrayLength());
        foreach (var element in args.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                return InvalidRunInTerminal("args must be a non-empty array of strings.");
            }

            argv.Add(element.GetString()!);
        }

        var environment = new Dictionary<string, string?>();
        if (arguments.TryGetProperty("env", out var env))
        {
            if (env.ValueKind != JsonValueKind.Object || env.EnumerateObject().Count() > MaxRunInTerminalItems)
            {
                return InvalidRunInTerminal("env must be an object of strings or nulls.");
            }

            foreach (var entry in env.EnumerateObject())
            {
                if (entry.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    return InvalidRunInTerminal("env must be an object of strings or nulls.");
                }

                environment[entry.Name] = entry.Value.ValueKind == JsonValueKind.Null ? null : entry.Value.GetString();
            }
        }

        var title = arguments.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String
            ? titleElement.GetString()
            : null;
        return OperationResult.Success(new RunInTerminalRequest(cwd.GetString()!, argv, environment, title));
    }

    private static OperationResult<RunInTerminalRequest> InvalidRunInTerminal(string message) =>
        OperationResult<RunInTerminalRequest>.Failure(ErrorCodes.InvalidArgument, $"Invalid runInTerminal request: {message}");

    /// <summary>
    /// Writes one client message. The sequence number is assigned and the message written under one gate, so
    /// numbers increase by one in wire order. Never throws; a failed write closes the connection.
    /// </summary>
    private async Task SendAsync(PendingRequest? pending, Action<Utf8JsonWriter> writeMembers)
    {
        try
        {
            await _sendGate.WaitAsync(_closed).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            pending?.Completion.TrySetResult(CloseReason!);
            return;
        }

        try
        {
            if (pending is not null)
            {
                lock (_pending)
                {
                    if (_closeReason is not null)
                    {
                        pending.Completion.TrySetResult(_closeReason);
                        return;
                    }

                    if (pending.Completion.Task.IsCompleted)
                    {
                        // Given up while queued behind another write: nothing was sent, so nothing to cancel.
                        return;
                    }

                    pending.Seq = _seq + 1;
                    _pending.Add(pending.Seq, pending);
                }
            }

            _seq++;
            _sendBuffer.ResetWrittenCount();
            _sendJson.Reset();
            _sendJson.WriteStartObject();
            _sendJson.WriteNumber("seq", _seq);
            writeMembers(_sendJson);
            _sendJson.WriteEndObject();
            _sendJson.Flush();
            var written = await _writer.WriteAsync(_sendBuffer.WrittenMemory, _closed).ConfigureAwait(false);
            if (!written.IsSuccess)
            {
                Close(ErrorCodes.ProviderFailure, written.Error.Details?.GetValueOrDefault("reason") ?? written.Error.Code, written.Error.Message);
            }
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            // The arguments could not be serialized. Nothing reached the wire, so the number is free again.
            _seq--;
            Complete(pending, new OperationError(ErrorCodes.Internal, $"The request could not be serialized: {OperationError.FromException(exception).Message}"));
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>The caller stopped waiting (timeout or cancellation).</summary>
    private void Abandon(PendingRequest pending, OperationError error)
    {
        if (!pending.Completion.TrySetResult(error))
        {
            return;
        }

        int seq;
        lock (_pending)
        {
            seq = pending.Seq;
            if (pending.OnResponse is null)
            {
                // With a hook, the entry stays so a late response still updates the owner's state.
                _pending.Remove(seq);
            }
        }

        if (seq != 0 && CancelRequestSupported && pending.Command != "cancel")
        {
            _ = SendAsync(new PendingRequest("cancel", null), json =>
            {
                json.WriteString("type", "request");
                json.WriteString("command", "cancel");
                json.WriteStartObject("arguments");
                json.WriteNumber("requestId", seq);
                json.WriteEndObject();
            });
        }
    }

    private void Complete(PendingRequest? pending, OperationError error)
    {
        if (pending is null)
        {
            return;
        }

        lock (_pending)
        {
            _pending.Remove(pending.Seq);
        }

        pending.Completion.TrySetResult(error);
    }

    private void Close(string code, string cause, string message)
    {
        PendingRequest[] abandoned;
        OperationError reason;
        lock (_pending)
        {
            if (_closeReason is not null)
            {
                return;
            }

            reason = _closeReason = new OperationError(code, message, new Dictionary<string, string>
            {
                ["reason"] = "disconnected",
                ["cause"] = cause,
            });
            abandoned = [.. _pending.Values];
            _pending.Clear();
        }

        _lifetime.Cancel();
        _onClosed(reason);
        foreach (var pending in abandoned)
        {
            pending.Completion.TrySetResult(reason);
        }
    }

    private static string ReadString(ref Utf8JsonReader reader, string property)
    {
        reader.Read();
        return reader.TokenType == JsonTokenType.String
            ? reader.GetString()!
            : throw new JsonException($"'{property}' must be a string.");
    }

    private static int ReadInteger(ref Utf8JsonReader reader, string property)
    {
        reader.Read();
        return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value)
            ? value
            : throw new JsonException($"'{property}' must be a 32-bit integer.");
    }

    private sealed class PendingRequest(string command, Action<OperationResult<JsonElement>>? onResponse)
    {
        public string Command { get; } = command;

        public Action<OperationResult<JsonElement>>? OnResponse { get; } = onResponse;

        public TaskCompletionSource<OperationResult<JsonElement>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The request's <c>seq</c>; 0 until it is sent. Guarded by the pending-table lock.</summary>
        public int Seq { get; set; }
    }
}

/// <summary>Maps a failed DAP response (<c>Response.message</c>, <c>ErrorResponse.body.error</c>) to a structured error.</summary>
internal static class DapErrors
{
    public static OperationError FromResponse(string command, string? message, JsonElement body)
    {
        // Predefined `message` values (DAP 1.71 Response): 'cancelled' — the request was cancelled;
        // 'notStopped' — the request may be retried once the adapter is in a 'stopped' state.
        var (code, reason) = message switch
        {
            "cancelled" => (ErrorCodes.Cancelled, "cancelled"),
            "notStopped" => (ErrorCodes.InvalidState, "not_stopped"),
            _ => (ErrorCodes.ProviderFailure, "request_failed"),
        };
        var details = new Dictionary<string, string>
        {
            ["reason"] = reason,
            ["command"] = command,
        };
        if (message is not null)
        {
            details["adapterMessage"] = message;
        }

        string? text = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            if (error.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number)
            {
                details["errorId"] = id.GetRawText();
            }

            if (error.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
            {
                details["url"] = url.GetString()!;
            }

            if (error.TryGetProperty("showUser", out var showUser) && showUser.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                details["showUser"] = showUser.ValueKind == JsonValueKind.True ? "true" : "false";
            }

            if (error.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String)
            {
                error.TryGetProperty("variables", out var variables);
                text = Format(format.GetString()!, variables);
            }
        }

        text ??= string.IsNullOrEmpty(message) ? $"The debug adapter rejected the '{command}' request." : message;
        return new OperationError(code, text, details);
    }

    /// <summary>
    /// True when <paramref name="error"/> is the adapter's own answer (a response with <c>success: false</c>), as
    /// opposed to a local timeout or cancellation or the end of the connection.
    /// </summary>
    public static bool IsAdapterRejection(OperationError error) =>
        error.Details is { } details
        && details.TryGetValue("reason", out var reason)
        && reason is "request_failed" or "not_stopped" or "cancelled";

    /// <summary>Replaces <c>{name}</c> with <c>variables[name]</c> (DAP <c>Message.format</c>); unknown names stay as written.</summary>
    private static string Format(string format, JsonElement variables)
    {
        if (variables.ValueKind != JsonValueKind.Object || !format.Contains('{'))
        {
            return format;
        }

        var text = new StringBuilder(format.Length + 32);
        var position = 0;
        while (position < format.Length)
        {
            var open = format.IndexOf('{', position);
            var close = open < 0 ? -1 : format.IndexOf('}', open + 1);
            if (close < 0)
            {
                break;
            }

            text.Append(format, position, open - position);
            if (variables.TryGetProperty(format.AsSpan(open + 1, close - open - 1), out var value) && value.ValueKind == JsonValueKind.String)
            {
                text.Append(value.GetString());
            }
            else
            {
                text.Append(format, open, close - open + 1);
            }

            position = close + 1;
        }

        return text.Append(format, position, format.Length - position).ToString();
    }
}
