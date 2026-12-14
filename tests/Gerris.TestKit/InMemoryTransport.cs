using System.IO.Pipelines;
using System.Text;

namespace Gerris.TestKit;

/// <summary>
/// Two connected in-memory endpoints (like the stdin/stdout pair of a language server or debug adapter).
/// Disconnect is signalled through the pipes themselves, so tests never need timing sleeps.
/// </summary>
public static class InMemoryTransport
{
    public static (TransportEndpoint Client, TransportEndpoint Server) CreatePair()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var client = new TransportEndpoint(serverToClient.Reader, clientToServer.Writer);
        var server = new TransportEndpoint(clientToServer.Reader, serverToClient.Writer);
        client.Peer = server;
        server.Peer = client;
        return (client, server);
    }
}

public sealed class TransportEndpoint
{
    private readonly PipeReader _reader;
    private readonly PipeWriter _writer;
    private volatile bool _disconnected;

    internal TransportEndpoint(PipeReader reader, PipeWriter writer)
    {
        _reader = reader;
        _writer = writer;
        Input = reader.AsStream(leaveOpen: true);
        Output = new GuardedWriteStream(writer.AsStream(leaveOpen: true), this);
    }

    /// <summary>Bytes written by the peer.</summary>
    public Stream Input { get; }

    /// <summary>Bytes delivered to the peer. Throws <see cref="IOException"/> once either side disconnected.</summary>
    public Stream Output { get; }

    internal TransportEndpoint Peer { get; set; } = null!;

    internal bool IsBroken => _disconnected || Peer._disconnected;

    /// <summary>Orderly close: the peer reads end-of-stream after any data already written; later writes fail.</summary>
    public void Disconnect()
    {
        _disconnected = true;
        _writer.Complete();
        _reader.Complete();
    }

    /// <summary>Abnormal close: the peer's pending and future reads throw <paramref name="error"/>.</summary>
    public void Abort(Exception? error = null)
    {
        _disconnected = true;
        _writer.Complete(error ?? new IOException("Transport aborted."));
        _reader.Complete();
    }

    private sealed class GuardedWriteStream(Stream inner, TransportEndpoint owner) : Stream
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

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ThrowIfBroken();
            inner.Write(buffer);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfBroken();
            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
            ThrowIfBroken();
            inner.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            ThrowIfBroken();
            return inner.FlushAsync(cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void ThrowIfBroken()
        {
            if (owner.IsBroken)
            {
                throw new IOException("The transport is disconnected.");
            }
        }
    }
}

/// <summary>
/// Minimal independent Content-Length framing (LSP/DAP base protocol) for fake peers. Deliberately separate from
/// the product implementation so tests compare against an independent oracle.
/// </summary>
public static class ContentLengthFraming
{
    public static async Task WriteFrameAsync(Stream stream, string payload, CancellationToken cancellationToken = default)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>Next frame payload, or null on a clean end of stream between frames.</summary>
    /// <exception cref="EndOfStreamException">The stream ended inside a frame.</exception>
    public static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new List<byte>(64);
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
            {
                return header.Count == 0 ? null : throw new EndOfStreamException("Stream ended inside a frame header.");
            }

            header.Add(one[0]);
            if (header.Count >= 4 && header[^4] == '\r' && header[^3] == '\n' && header[^2] == '\r' && header[^1] == '\n')
            {
                break;
            }
        }

        var length = -1;
        foreach (var line in Encoding.ASCII.GetString([.. header]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                length = int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        if (length < 0)
        {
            throw new InvalidDataException("Frame header has no Content-Length.");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken);
        return Encoding.UTF8.GetString(body);
    }
}
