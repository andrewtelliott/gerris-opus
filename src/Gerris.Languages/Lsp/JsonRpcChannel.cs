using System.Buffers;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Platform.Protocol;

namespace Gerris.Languages.Lsp;

internal enum JsonRpcReadStatus
{
    /// <summary>A valid message; see <see cref="JsonRpcReadResult.Message"/>.</summary>
    Message,

    /// <summary>
    /// A correctly framed message whose content was rejected; see <see cref="JsonRpcReadResult.Invalid"/>. Reading
    /// continues with the next message.
    /// </summary>
    Invalid,

    /// <summary>The peer closed the stream between messages.</summary>
    EndOfStream,

    /// <summary>
    /// Framing or the transport failed; see <see cref="JsonRpcReadResult.Error"/>. Final, except for
    /// <c>cancelled</c>.
    /// </summary>
    Failed,
}

internal readonly struct JsonRpcReadResult
{
    internal JsonRpcReadResult(JsonRpcReadStatus status, JsonRpcMessage? message, JsonRpcDecodeFailure? invalid, OperationError? error)
    {
        Status = status;
        Message = message;
        Invalid = invalid;
        Error = error;
    }

    public JsonRpcReadStatus Status { get; }

    public JsonRpcMessage? Message { get; }

    public JsonRpcDecodeFailure? Invalid { get; }

    public OperationError? Error { get; }
}

/// <summary>
/// JSON-RPC 2.0 messages over the LSP base protocol: each message is one <c>Content-Length</c> frame
/// (<see cref="FramedMessageReader"/>, <see cref="FramedMessageWriter"/>) holding one UTF-8 JSON object
/// (<see cref="JsonRpcMessage"/>). It moves messages only; matching responses to requests is the caller's job.
/// <para>
/// Reading never throws for input: content that is not a valid message is reported as
/// <see cref="JsonRpcReadStatus.Invalid"/> and the next read delivers the following message, because the frame
/// already told where that starts. A framing failure (<c>provider_failure</c> with details <c>reason</c> =
/// <c>invalid_header</c>, <c>unexpected_eof</c> or <c>io_error</c>; <c>limit_exceeded</c> with
/// <c>header_too_large</c> or <c>body_too_large</c>) is final and repeated by every later read; a
/// <c>cancelled</c> read lost nothing and can be followed by another. One read at a time.
/// </para>
/// <para>
/// Writes may come from any thread and never interleave. The streams are not owned; dispose the channel once
/// reading has stopped.
/// </para>
/// </summary>
internal sealed class JsonRpcChannel : IDisposable
{
    private const int InitialSendCapacity = 512;
    private const int RetainedSendCapacity = 64 * 1024;

    private readonly FramedMessageReader _reader;
    private readonly FramedMessageWriter _writer;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Utf8JsonWriter _sendJson;
    private ArrayBufferWriter<byte> _sendBuffer = new(InitialSendCapacity);

    public JsonRpcChannel(Stream input, Stream output, FramingLimits? limits = null)
    {
        _reader = new FramedMessageReader(input, limits);
        _writer = new FramedMessageWriter(output);
        _sendJson = new Utf8JsonWriter(_sendBuffer, JsonRpcMessage.WriterOptions);
    }

    /// <summary>Reads and decodes the next message.</summary>
    public async ValueTask<JsonRpcReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        var frame = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        switch (frame.Status)
        {
            case FrameReadStatus.Frame:
                var message = JsonRpcMessage.Decode(frame.Payload.Span, out var failure);
                return new JsonRpcReadResult(message is null ? JsonRpcReadStatus.Invalid : JsonRpcReadStatus.Message, message, failure, null);
            case FrameReadStatus.EndOfStream:
                return new JsonRpcReadResult(JsonRpcReadStatus.EndOfStream, null, null, null);
            default:
                return new JsonRpcReadResult(JsonRpcReadStatus.Failed, null, null, frame.Error);
        }
    }

    /// <summary>
    /// Encodes <paramref name="message"/> and writes it as one frame. Transport conditions are returned, not
    /// thrown: <c>provider_failure</c> (details <c>reason</c> = <c>io_error</c> or <c>broken_frame</c>) or
    /// <c>cancelled</c>; a cancellation before the frame starts leaves the channel usable.
    /// </summary>
    public async ValueTask<OperationResult<Unit>> WriteAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        try
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.Cancelled, "Writing a message was cancelled.");
        }

        try
        {
            _sendBuffer.ResetWrittenCount();
            _sendJson.Reset();
            message.WriteTo(_sendJson);
            _sendJson.Flush();
            return await _writer.WriteAsync(_sendBuffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (_sendBuffer.Capacity > RetainedSendCapacity)
            {
                // One large message must not pin its buffer for the lifetime of the connection.
                _sendBuffer = new ArrayBufferWriter<byte>(InitialSendCapacity);
                _sendJson.Reset(_sendBuffer);
            }

            _sendGate.Release();
        }
    }

    /// <summary>Releases the read buffer; later reads fail with <c>invalid_state</c>.</summary>
    public void Dispose() => _reader.Dispose();
}
