using System.Buffers.Text;
using Gerris.Core.Results;

namespace Gerris.Platform.Protocol;

/// <summary>
/// Writes messages of the DAP/LSP base protocol: <c>Content-Length: &lt;bytes&gt;\r\n\r\n</c> followed by the content
/// (see <see cref="FramedMessageReader"/> for the specification reference). Concurrent writers are serialized so
/// messages never interleave. Transport conditions never throw: they are reported as <c>provider_failure</c>
/// (details <c>reason</c> = <c>io_error</c> or <c>broken_frame</c>) or <c>cancelled</c>. The stream is not owned.
/// </summary>
public sealed class FramedMessageWriter
{
    private static ReadOnlySpan<byte> Prefix => "Content-Length: "u8;

    private readonly Stream _output;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly byte[] _scratch = new byte[4096];
    private OperationError? _fault;

    public FramedMessageWriter(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
    }

    /// <summary>
    /// Writes one message and flushes. <paramref name="payload"/> is the UTF-8 content part. A cancellation that
    /// arrives before the message starts leaves the writer usable; one that interrupts the message may have left
    /// part of it on the wire, so every later write fails with <c>broken_frame</c>.
    /// </summary>
    public async ValueTask<OperationResult<Unit>> WriteAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }

        try
        {
            if (_fault is not null)
            {
                return _fault;
            }

            Prefix.CopyTo(_scratch);
            Utf8Formatter.TryFormat(payload.Length, _scratch.AsSpan(Prefix.Length), out var digits);
            var headerLength = Prefix.Length + digits;
            "\r\n\r\n"u8.CopyTo(_scratch.AsSpan(headerLength));
            headerLength += 4;

            if (payload.Length <= _scratch.Length - headerLength)
            {
                // A small message goes out in one write: copying it costs less than a second system call.
                payload.Span.CopyTo(_scratch.AsSpan(headerLength));
                await _output.WriteAsync(_scratch.AsMemory(0, headerLength + payload.Length), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _output.WriteAsync(_scratch.AsMemory(0, headerLength), cancellationToken).ConfigureAwait(false);
                await _output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return OperationResult.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _fault = new OperationError(ErrorCodes.ProviderFailure, "An earlier message was cancelled while it was being written, so the stream is no longer framed.", new Dictionary<string, string>
            {
                ["reason"] = "broken_frame",
            });
            return Cancelled();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            _fault = new OperationError(ErrorCodes.ProviderFailure, $"Writing a message failed: {OperationError.FromException(exception).Message}", new Dictionary<string, string>
            {
                ["reason"] = "io_error",
            });
            return _fault;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static OperationResult<Unit> Cancelled() =>
        OperationResult<Unit>.Failure(ErrorCodes.Cancelled, "Writing a message was cancelled.");
}
