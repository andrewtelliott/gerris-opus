using System.Text;
using Gerris.Core.Results;

namespace Gerris.Tools.Terminals;

/// <summary>How a scrollback line ended.</summary>
public enum TerminalLineEnd
{
    /// <summary>The newest line; more output may still extend it.</summary>
    Open,

    /// <summary>Ended by a line feed (the terminator is not part of the text).</summary>
    Newline,

    /// <summary>Split because it reached <see cref="TerminalScrollback.MaxLineBytes"/>; the next line continues it.</summary>
    Wrapped,
}

/// <summary>One line of raw terminal output (escape sequences included) with its stream-unique sequence (first line is 1).</summary>
public readonly record struct TerminalLine(long Sequence, string Text, TerminalLineEnd End);

/// <summary>
/// Lines after a cursor. <see cref="MissedLines"/> counts lines the reader never saw because the cap evicted them
/// before it read them. <see cref="NextCursor"/> continues the read; it never passes an <see cref="TerminalLineEnd.Open"/>
/// line, so that line is returned again once it has grown or ended. <see cref="TruncatedBytes"/> is the text evicted
/// so far for all readers; <see cref="TotalBytes"/> is all output received so far (UTF-8, line ends included) and
/// only ever grows, which lets a reader wait for "anything newer than this page".
/// </summary>
public sealed record TerminalOutputPage(
    IReadOnlyList<TerminalLine> Lines,
    long NextCursor,
    long MissedLines,
    long OldestRetained,
    long Latest,
    long TruncatedBytes,
    long TotalBytes)
{
    /// <summary>True when this reader lost output to the scrollback cap.</summary>
    public bool Truncated => MissedLines > 0;
}

/// <summary>
/// Terminal output history capped by UTF-8 byte size and by line count. Output is split into lines at line feeds
/// (a carriage return directly before one is dropped); when either cap is exceeded the oldest whole lines are
/// evicted and counted. Lines never exceed <see cref="MaxLineBytes"/>, so a page of lines is always bounded.
/// Thread-safe: one writer appends while any number of readers page by sequence.
/// </summary>
public sealed class TerminalScrollback
{
    private const int LineByteLimit = 8192;

    private readonly Lock _gate = new();
    private readonly StringBuilder _open = new();
    private Entry[] _lines = new Entry[16];
    private int _head;
    private int _count;
    private long _firstSequence = 1;
    private int _openBytes;
    private bool _hasOpen;
    private long _retainedBytes;
    private long _truncatedBytes;
    private long _evictedLines;
    private long _totalBytes;

    public TerminalScrollback(int maxBytes, int maxLines)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLines, 1);
        MaxBytes = maxBytes;
        MaxLines = maxLines;
    }

    public int MaxBytes { get; }

    public int MaxLines { get; }

    /// <summary>Longest line kept in one piece, in UTF-8 bytes; longer output continues on a <see cref="TerminalLineEnd.Wrapped"/> line.</summary>
    public int MaxLineBytes => Math.Min(MaxBytes, LineByteLimit);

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

    public int LineCount
    {
        get
        {
            lock (_gate)
            {
                return _count + (_hasOpen ? 1 : 0);
            }
        }
    }

    /// <summary>Whole lines dropped so far to respect the caps.</summary>
    public long EvictedLines
    {
        get
        {
            lock (_gate)
            {
                return _evictedLines;
            }
        }
    }

    /// <summary>Sequence of the newest line (0 before any output).</summary>
    public long Latest
    {
        get
        {
            lock (_gate)
            {
                return LatestLocked;
            }
        }
    }

    private long LatestLocked => _firstSequence + _count - (_hasOpen ? 0 : 1);

    public void Append(ReadOnlySpan<char> text)
    {
        lock (_gate)
        {
            _totalBytes += Encoding.UTF8.GetByteCount(text);
            while (!text.IsEmpty)
            {
                var newline = text.IndexOf('\n');
                AppendToOpenLine(newline < 0 ? text : text[..newline]);
                if (newline < 0)
                {
                    break;
                }

                if (_open.Length > 0 && _open[^1] == '\r')
                {
                    _open.Length--;
                    _openBytes--;
                    _retainedBytes--;
                }

                CloseOpenLine(wrapped: false);
                text = text[(newline + 1)..];
            }

            Evict();
        }
    }

    /// <summary>
    /// Lines with sequence &gt; <paramref name="afterSequence"/>, oldest first: at most <paramref name="maxLines"/>
    /// and, beyond the first line, at most <paramref name="maxBytes"/> UTF-8 bytes of text.
    /// </summary>
    public OperationResult<TerminalOutputPage> Read(long afterSequence, int maxLines, int maxBytes)
    {
        if (maxLines < 1 || maxBytes < 1)
        {
            return OperationResult<TerminalOutputPage>.Failure(ErrorCodes.InvalidArgument, "maxLines and maxBytes must be at least 1.");
        }

        lock (_gate)
        {
            var latest = LatestLocked;
            if (afterSequence < 0 || afterSequence > latest)
            {
                return OperationResult<TerminalOutputPage>.Failure(
                    ErrorCodes.InvalidArgument, $"Cursor {afterSequence} is outside [0, {latest}].");
            }

            var first = Math.Max(afterSequence + 1, _firstSequence);
            var lines = new List<TerminalLine>();
            var bytes = 0L;
            var next = first - 1;
            for (var sequence = first; sequence <= latest && lines.Count < maxLines; sequence++)
            {
                var index = (int)(sequence - _firstSequence);
                var isOpen = index == _count;
                var lineBytes = isOpen ? _openBytes : At(index).Bytes;
                if (lines.Count > 0 && bytes + lineBytes > maxBytes)
                {
                    break;
                }

                bytes += lineBytes;
                if (isOpen)
                {
                    lines.Add(new TerminalLine(sequence, _open.ToString(), TerminalLineEnd.Open));
                }
                else
                {
                    ref var entry = ref At(index);
                    lines.Add(new TerminalLine(sequence, entry.Text, entry.Wrapped ? TerminalLineEnd.Wrapped : TerminalLineEnd.Newline));
                    next = sequence;
                }
            }

            return OperationResult.Success(new TerminalOutputPage(
                lines,
                Math.Max(next, afterSequence),
                Math.Max(0, _firstSequence - afterSequence - 1),
                latest < _firstSequence ? 0 : _firstSequence,
                latest,
                _truncatedBytes,
                _totalBytes));
        }
    }

    private void AppendToOpenLine(ReadOnlySpan<char> text)
    {
        var limit = MaxLineBytes;
        while (!text.IsEmpty)
        {
            // Fast path: even at 3 bytes per UTF-16 unit the rest fits on the open line.
            if (_openBytes + (3L * text.Length) <= limit)
            {
                Extend(text, Encoding.UTF8.GetByteCount(text));
                return;
            }

            var taken = 0;
            var takenBytes = 0;
            while (taken < text.Length)
            {
                var width = char.IsHighSurrogate(text[taken]) && taken + 1 < text.Length && char.IsLowSurrogate(text[taken + 1]) ? 2 : 1;
                var bytes = Encoding.UTF8.GetByteCount(text.Slice(taken, width));
                if (_openBytes + takenBytes + bytes > limit)
                {
                    break;
                }

                taken += width;
                takenBytes += bytes;
            }

            Extend(text[..taken], takenBytes);
            text = text[taken..];
            if (!text.IsEmpty)
            {
                CloseOpenLine(wrapped: true);
            }
        }
    }

    private void Extend(ReadOnlySpan<char> text, int bytes)
    {
        if (text.IsEmpty)
        {
            return;
        }

        _open.Append(text);
        _openBytes += bytes;
        _retainedBytes += bytes;
        _hasOpen = true;
    }

    private void CloseOpenLine(bool wrapped)
    {
        if (_count == _lines.Length)
        {
            var grown = new Entry[_lines.Length * 2];
            for (var i = 0; i < _count; i++)
            {
                grown[i] = At(i);
            }

            _lines = grown;
            _head = 0;
        }

        _lines[(_head + _count) % _lines.Length] = new Entry(_open.ToString(), _openBytes, wrapped);
        _count++;
        _open.Clear();
        _openBytes = 0;
        _hasOpen = false;
        Evict();
    }

    private void Evict()
    {
        while (_count > 0 && (_retainedBytes > MaxBytes || _count + (_hasOpen ? 1 : 0) > MaxLines))
        {
            EvictOldest();
        }
    }

    private void EvictOldest()
    {
        ref var oldest = ref _lines[_head];
        _retainedBytes -= oldest.Bytes;
        _truncatedBytes += oldest.Bytes;
        _evictedLines++;
        oldest = default;
        _head = (_head + 1) % _lines.Length;
        _count--;
        _firstSequence++;
    }

    private ref Entry At(int index) => ref _lines[(_head + index) % _lines.Length];

    private record struct Entry(string Text, int Bytes, bool Wrapped);
}
