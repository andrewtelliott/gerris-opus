namespace Gerris.Platform.Tests.Protocol;

/// <summary>
/// A read-only stream that hands out exactly the scripted chunks, one per read at most, so fragmentation is
/// deterministic. A null chunk pauses the stream until <see cref="Resume"/> (the pause honors cancellation);
/// after the last chunk the stream ends, or throws <paramref name="failure"/> when one is given.
/// </summary>
internal sealed class ScriptedStream(IEnumerable<byte[]?> chunks, Exception? failure = null) : Stream
{
    private readonly IEnumerator<byte[]?> _chunks = chunks.GetEnumerator();
    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? _current;
    private int _offset;

    public int ReadCalls { get; private set; }

    public long BytesRead { get; private set; }

    /// <summary>Completes when a read reaches the pause.</summary>
    public Task Paused => _paused.Task;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public void Resume() => _resumed.TrySetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ReadCalls++;
        while (_current is null || _offset == _current.Length)
        {
            if (!_chunks.MoveNext())
            {
                return failure is null ? 0 : throw failure;
            }

            _current = _chunks.Current;
            _offset = 0;
            if (_current is null)
            {
                _paused.TrySetResult();
                await _resumed.Task.WaitAsync(cancellationToken);
            }
        }

        var count = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, count).CopyTo(buffer);
        _offset += count;
        BytesRead += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public static IEnumerable<byte[]> Split(byte[] data, int chunkSize)
    {
        for (var offset = 0; offset < data.Length; offset += Math.Min(chunkSize, data.Length - offset))
        {
            yield return data.AsSpan(offset, Math.Min(chunkSize, data.Length - offset)).ToArray();
        }
    }

    public static IEnumerable<byte[]> Endless(byte value)
    {
        var chunk = new byte[1024];
        Array.Fill(chunk, value);
        while (true)
        {
            yield return chunk;
        }
    }
}
