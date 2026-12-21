namespace Gerris.Mcp;

/// <summary>
/// Passes a newline-delimited input stream through unchanged and fails with an <see cref="IOException"/> as soon as
/// one line (the bytes before its newline) exceeds <see cref="MaxLineBytes"/>. The official transport otherwise buffers
/// a line of any length, so a client that never sends a newline would grow the server's memory without bound.
/// </summary>
internal sealed class LineLimitStream(Stream inner) : Stream
{
    /// <summary>Largest line (excluding its newline) accepted from a client.</summary>
    public const int MaxLineBytes = 16 * 1024 * 1024;

    private int _lineBytes;

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Account(buffer.AsSpan(offset, read));
        return read;
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Account(buffer.Span[..read]);
        return read;
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Account(ReadOnlySpan<byte> chunk)
    {
        while (true)
        {
            var newline = chunk.IndexOf((byte)'\n');
            var segment = newline < 0 ? chunk.Length : newline;
            if (segment > MaxLineBytes - _lineBytes)
            {
                throw new IOException($"A message line exceeds the limit of {MaxLineBytes} bytes without a newline.");
            }

            if (newline < 0)
            {
                _lineBytes += segment;
                return;
            }

            _lineBytes = 0;
            chunk = chunk[(newline + 1)..];
        }
    }
}
