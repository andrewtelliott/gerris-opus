using System.Buffers;
using Gerris.Core.Results;

namespace Gerris.Platform.Protocol;

/// <summary>
/// Size bounds for Content-Length framed input. A peer that exceeds them is cut off instead of being buffered.
/// </summary>
/// <param name="MaxHeaderBytes">Largest header part accepted, including its terminating blank line.</param>
/// <param name="MaxBodyBytes">Largest content part accepted (the <c>Content-Length</c> value).</param>
public sealed record FramingLimits(int MaxHeaderBytes = 4096, int MaxBodyBytes = 64 * 1024 * 1024)
{
    public static FramingLimits Default { get; } = new();
}

public enum FrameReadStatus
{
    /// <summary>A complete message; see <see cref="FrameReadResult.Payload"/>.</summary>
    Frame,

    /// <summary>The peer closed the stream between messages.</summary>
    EndOfStream,

    /// <summary>See <see cref="FrameReadResult.Error"/>.</summary>
    Failed,
}

public readonly struct FrameReadResult
{
    internal FrameReadResult(FrameReadStatus status, ReadOnlyMemory<byte> payload, OperationError? error)
    {
        Status = status;
        Payload = payload;
        Error = error;
    }

    public FrameReadStatus Status { get; }

    /// <summary>
    /// The content part (UTF-8 by protocol; not validated here). It points into the reader's buffer and is valid
    /// only until the next <see cref="FramedMessageReader.ReadAsync"/> or the reader's disposal.
    /// </summary>
    public ReadOnlyMemory<byte> Payload { get; }

    public OperationError? Error { get; }
}

/// <summary>
/// Reads messages of the base protocol shared by the Debug Adapter Protocol and the Language Server Protocol:
/// an ASCII header part of <c>Name: value\r\n</c> fields ending with an empty line, where <c>Content-Length</c>
/// gives the byte length of the content part that follows.
/// (DAP 1.71 overview "Base protocol", https://microsoft.github.io/debug-adapter-protocol/overview; LSP 3.17 "Base
/// Protocol" uses the same framing and adds an optional <c>Content-Type</c> field. Captured 2026-12-14.)
/// <para>
/// Input conditions never throw: they are reported as <see cref="FrameReadStatus.Failed"/> with
/// <c>provider_failure</c> (details <c>reason</c> = <c>invalid_header</c>, <c>unexpected_eof</c> or <c>io_error</c>),
/// <c>limit_exceeded</c> (<c>header_too_large</c>, <c>body_too_large</c>) or <c>cancelled</c>. Every failure except
/// <c>cancelled</c> is final, because the position of the next message is unknown; a cancelled read consumed
/// nothing that is lost, so reading can resume. One read at a time; the stream is not owned.
/// </para>
/// </summary>
public sealed class FramedMessageReader : IDisposable
{
    private const int BaseCapacity = 16 * 1024;
    private const int RetainedCapacity = 64 * 1024;

    private static ReadOnlySpan<byte> HeaderTerminator => "\r\n\r\n"u8;

    private readonly Stream _input;
    private readonly FramingLimits _limits;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private int _scanned;
    private int _bodyLength = -1;
    private FrameReadResult? _final;

    public FramedMessageReader(Stream input, FramingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        _limits = limits ?? FramingLimits.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxHeaderBytes, 32, nameof(limits));
        ArgumentOutOfRangeException.ThrowIfNegative(_limits.MaxBodyBytes, nameof(limits));
        _input = input;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(BaseCapacity, _limits.MaxHeaderBytes));
    }

    /// <summary>Reads the next message. Never throws for input, transport or cancellation conditions.</summary>
    public async ValueTask<FrameReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (_final is { } final)
        {
            return final;
        }

        ReleasePreviousFrame();
        try
        {
            while (_bodyLength < 0)
            {
                var terminator = _buffer.AsSpan(_scanned, _end - _scanned).IndexOf(HeaderTerminator);
                if (terminator >= 0)
                {
                    var headerEnd = _scanned + terminator + HeaderTerminator.Length;
                    if (headerEnd - _start > _limits.MaxHeaderBytes)
                    {
                        return Fail(HeaderTooLarge());
                    }

                    if (ParseHeader(_buffer.AsSpan(_start, headerEnd - _start - HeaderTerminator.Length), out var length) is { } invalid)
                    {
                        return Fail(invalid);
                    }

                    if (length > _limits.MaxBodyBytes)
                    {
                        return Fail(new OperationError(ErrorCodes.LimitExceeded, $"Message content of {length} bytes exceeds the limit of {_limits.MaxBodyBytes} bytes.", new Dictionary<string, string>
                        {
                            ["reason"] = "body_too_large",
                            ["limit"] = _limits.MaxBodyBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["length"] = length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        }));
                    }

                    _start = _scanned = headerEnd;
                    _bodyLength = (int)length;
                    break;
                }

                if (_end - _start >= _limits.MaxHeaderBytes)
                {
                    return Fail(HeaderTooLarge());
                }

                // A terminator split across reads starts at most three bytes before the new data.
                _scanned = Math.Max(_start, _end - (HeaderTerminator.Length - 1));
                EnsureCapacity(_limits.MaxHeaderBytes);
                var read = await _input.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return _end == _start
                        ? Finish(new FrameReadResult(FrameReadStatus.EndOfStream, default, null))
                        : Fail(UnexpectedEof($"The stream ended inside a message header after {_end - _start} bytes."));
                }

                _end += read;
            }

            // Grows with the bytes received (doubling, capped at the declared length), so a large declared length
            // costs only what has actually arrived.
            while (_end - _start < _bodyLength)
            {
                if (_end == _buffer.Length)
                {
                    EnsureCapacity(Math.Min(_bodyLength, 2 * _buffer.Length));
                }

                var read = await _input.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return Fail(UnexpectedEof($"The stream ended after {_end - _start} of {_bodyLength} content bytes."));
                }

                _end += read;
            }

            var payload = new ReadOnlyMemory<byte>(_buffer, _start, _bodyLength);
            _start = _scanned = _start + _bodyLength;
            _bodyLength = -1;
            return new FrameReadResult(FrameReadStatus.Frame, payload, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new FrameReadResult(FrameReadStatus.Failed, default, new OperationError(ErrorCodes.Cancelled, "Reading a message was cancelled."));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return Fail(new OperationError(ErrorCodes.ProviderFailure, $"Reading a message failed: {OperationError.FromException(exception).Message}", new Dictionary<string, string>
            {
                ["reason"] = "io_error",
            }));
        }
    }

    public void Dispose()
    {
        _final ??= new FrameReadResult(FrameReadStatus.Failed, default, new OperationError(ErrorCodes.InvalidState, "The message reader was disposed."));
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }

    /// <summary>
    /// Validates the header fields and extracts Content-Length. Field names are matched without regard to case
    /// (HTTP-style); unknown fields such as LSP's Content-Type are ignored.
    /// </summary>
    private static OperationError? ParseHeader(ReadOnlySpan<byte> header, out long contentLength)
    {
        contentLength = -1;
        if (header.ContainsAnyExceptInRange((byte)0x00, (byte)0x7F))
        {
            return InvalidHeader("The message header contains non-ASCII bytes.");
        }

        while (!header.IsEmpty)
        {
            var lineEnd = header.IndexOf("\r\n"u8);
            var line = lineEnd < 0 ? header : header[..lineEnd];
            header = lineEnd < 0 ? default : header[(lineEnd + 2)..];
            var colon = line.IndexOf((byte)':');
            if (colon <= 0)
            {
                return InvalidHeader("A message header field is not of the form 'Name: value'.");
            }

            if (!System.Text.Ascii.EqualsIgnoreCase(line[..colon], "Content-Length"u8))
            {
                continue;
            }

            if (contentLength >= 0)
            {
                return InvalidHeader("The message header has more than one Content-Length field.");
            }

            var value = line[(colon + 1)..].Trim(" \t"u8);
            if (value.IsEmpty || value.ContainsAnyExceptInRange((byte)'0', (byte)'9'))
            {
                return InvalidHeader("Content-Length is not a non-negative decimal number.");
            }

            contentLength = 0;
            foreach (var digit in value)
            {
                // Saturates far above any accepted limit instead of overflowing.
                contentLength = Math.Min((contentLength * 10) + (digit - '0'), long.MaxValue / 16);
            }
        }

        return contentLength < 0 ? InvalidHeader("The message header has no Content-Length field.") : null;
    }

    /// <summary>
    /// Makes room for <paramref name="frameBytes"/> bytes starting at the read position, by moving the buffered
    /// bytes to the front or, when the buffer is too small, into a larger one.
    /// </summary>
    private void EnsureCapacity(int frameBytes)
    {
        if (_buffer.Length - _start >= frameBytes)
        {
            return;
        }

        var buffered = _end - _start;
        var target = _buffer.Length >= frameBytes ? _buffer : ArrayPool<byte>.Shared.Rent(frameBytes);
        _buffer.AsSpan(_start, buffered).CopyTo(target);
        if (!ReferenceEquals(target, _buffer))
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = target;
        }

        _scanned -= _start;
        _start = 0;
        _end = buffered;
    }

    /// <summary>The previous payload is no longer referenced: reuse its space and drop an oversized buffer.</summary>
    private void ReleasePreviousFrame()
    {
        if (_start != _end)
        {
            return;
        }

        _start = _end = _scanned = 0;
        if (_buffer.Length > Math.Max(RetainedCapacity, _limits.MaxHeaderBytes))
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(BaseCapacity, _limits.MaxHeaderBytes));
        }
    }

    private FrameReadResult Fail(OperationError error) => Finish(new FrameReadResult(FrameReadStatus.Failed, default, error));

    private FrameReadResult Finish(FrameReadResult result)
    {
        _final = result;
        return result;
    }

    private OperationError HeaderTooLarge() =>
        new(ErrorCodes.LimitExceeded, $"The message header exceeds the limit of {_limits.MaxHeaderBytes} bytes.", new Dictionary<string, string>
        {
            ["reason"] = "header_too_large",
            ["limit"] = _limits.MaxHeaderBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

    private static OperationError InvalidHeader(string message) =>
        new(ErrorCodes.ProviderFailure, message, new Dictionary<string, string> { ["reason"] = "invalid_header" });

    private static OperationError UnexpectedEof(string message) =>
        new(ErrorCodes.ProviderFailure, message, new Dictionary<string, string> { ["reason"] = "unexpected_eof" });
}
