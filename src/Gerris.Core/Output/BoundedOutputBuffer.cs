using System.Text;

namespace Gerris.Core.Output;

/// <summary>One retained piece of output and the channel it came from (e.g. "stdout", "stderr", "console").</summary>
public sealed record OutputEntry(string Channel, string Text);

/// <summary>Retained output plus how much older output was dropped to respect the cap.</summary>
public sealed record OutputSnapshot(IReadOnlyList<OutputEntry> Entries, long TruncatedBytes, long TotalBytesWritten)
{
    public bool Truncated => TruncatedBytes > 0;

    /// <summary>Retained text, prefixed with an explicit marker when earlier output was dropped.</summary>
    public string Text =>
        (Truncated ? BoundedOutputBuffer.TruncationMarker(TruncatedBytes) : string.Empty) + string.Concat(Entries.Select(e => e.Text));
}

/// <summary>
/// Output retention capped by UTF-8 byte size. When the cap is exceeded the oldest output is evicted (trimming the
/// oldest entry at a character boundary if needed) and readers see a truncation marker with the dropped byte count.
/// Thread-safe; used for process, debugger and build output.
/// </summary>
public sealed class BoundedOutputBuffer
{
    private readonly Queue<Entry> _entries = new();
    private readonly Lock _gate = new();
    private long _retainedBytes;
    private long _truncatedBytes;
    private long _totalBytes;

    public BoundedOutputBuffer(int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        MaxBytes = maxBytes;
    }

    public int MaxBytes { get; }

    public long RetainedBytes
    {
        get
        {
            lock (_gate)
            {
                return _retainedBytes;
            }
        }
    }

    public static string TruncationMarker(long truncatedBytes) =>
        $"[gerris: {truncatedBytes} bytes of earlier output truncated]\n";

    public void Append(string channel, string text)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var bytes = Encoding.UTF8.GetByteCount(text);
        lock (_gate)
        {
            _totalBytes += bytes;
            _entries.Enqueue(new Entry(channel, text, bytes));
            _retainedBytes += bytes;
            while (_retainedBytes > MaxBytes)
            {
                var oldest = _entries.Peek();
                var excess = _retainedBytes - MaxBytes;
                if (oldest.Bytes <= excess)
                {
                    _entries.Dequeue();
                    _retainedBytes -= oldest.Bytes;
                    _truncatedBytes += oldest.Bytes;
                    continue;
                }

                var (kept, dropped) = DropPrefix(oldest.Text, excess);
                oldest.Text = kept;
                oldest.Bytes -= dropped;
                _retainedBytes -= dropped;
                _truncatedBytes += dropped;
            }
        }
    }

    public OutputSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new OutputSnapshot([.. _entries.Select(e => new OutputEntry(e.Channel, e.Text))], _truncatedBytes, _totalBytes);
        }
    }

    /// <summary>Removes whole characters (never half a surrogate pair) from the start until at least <paramref name="minBytes"/> are dropped.</summary>
    private static (string Kept, int Dropped) DropPrefix(string text, long minBytes)
    {
        var dropped = 0;
        var index = 0;
        while (index < text.Length && dropped < minBytes)
        {
            var width = char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
            dropped += Encoding.UTF8.GetByteCount(text.AsSpan(index, width));
            index += width;
        }

        return (text[index..], dropped);
    }

    private sealed class Entry(string channel, string text, int bytes)
    {
        public string Channel { get; } = channel;

        public string Text { get; set; } = text;

        public int Bytes { get; set; } = bytes;
    }
}
