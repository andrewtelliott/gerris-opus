using System.Text;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>
/// The DAP <c>output</c> categories that are retained (<c>telemetry</c> output is never shown, so it is not kept).
/// </summary>
public enum DebugOutputCategory
{
    /// <summary>Informational output from the debugger; also what a missing or unknown category means.</summary>
    Console,

    /// <summary>Debugger output the adapter asks to be highly visible.</summary>
    Important,

    /// <summary>Normal program output of the debuggee.</summary>
    Stdout,

    /// <summary>Error program output of the debuggee.</summary>
    Stderr,
}

/// <summary>DAP <c>output</c> grouping: how an entry changes the nesting of the entries after it.</summary>
public enum DebugOutputGroup
{
    None,

    /// <summary>Starts an expanded group named by the entry's text; later entries are its members.</summary>
    Start,

    /// <summary>Starts a collapsed group named by the entry's text; later entries are its members.</summary>
    StartCollapsed,

    /// <summary>Ends the current group; non-empty text is the unindented end of the group.</summary>
    End,
}

/// <summary>
/// One piece of debugger output with its buffer-unique sequence (the first entry is 1).
/// </summary>
/// <param name="Continued">
/// True when the output was longer than <see cref="DebugOutputBuffer.MaxEntryBytes"/> and the next entry continues
/// it; the pieces share category and location, and only the first carries the <paramref name="Group"/>.
/// </param>
/// <param name="Source">Where the output was produced, when the adapter reported it.</param>
/// <param name="Line">Line in <paramref name="Source"/> (1-based).</param>
/// <param name="Column">Position in <paramref name="Line"/> in UTF-16 code units (1-based).</param>
/// <param name="Bytes">What the entry counts against the byte cap: its text as UTF-8 plus the size of its source.</param>
public sealed record DebugOutputEntry(
    long Sequence,
    DebugOutputCategory Category,
    string Text,
    DebugOutputGroup Group,
    bool Continued,
    Source? Source,
    long? Line,
    long? Column,
    int Bytes);

/// <summary>
/// Entries after a cursor. <see cref="MissedEntries"/> counts entries the reader never saw because a cap dropped
/// them before it read them. <see cref="NextCursor"/> continues the read.
/// </summary>
public sealed record DebugOutputPage(
    IReadOnlyList<DebugOutputEntry> Entries,
    long NextCursor,
    long MissedEntries,
    long OldestRetained,
    long Latest,
    long DroppedBytes)
{
    /// <summary>True when this reader lost output to the buffer's caps.</summary>
    public bool Truncated => MissedEntries > 0;
}

/// <summary>
/// Debugger output history capped by entry count and by byte size. Entries keep their arrival order and category;
/// when either cap is exceeded the oldest whole entries are dropped and counted. No entry exceeds
/// <see cref="MaxEntryBytes"/> (longer output is split into <see cref="DebugOutputEntry.Continued"/> pieces), so
/// the newest output is always retained and a page of entries is always bounded.
/// Thread-safe: the session appends while any number of readers page by sequence.
/// </summary>
public sealed class DebugOutputBuffer
{
    public const int DefaultMaxEntries = 10_000;
    public const int DefaultMaxBytes = 1024 * 1024;

    private const int EntryByteLimit = 64 * 1024;

    private readonly Lock _gate = new();
    private DebugOutputEntry?[] _entries;
    private int _head;
    private int _count;
    private long _latest;
    private long _retainedBytes;
    private long _droppedBytes;

    public DebugOutputBuffer(int maxEntries = DefaultMaxEntries, int maxBytes = DefaultMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);

        // Room for one UTF-8 code point (4 bytes) next to a source of half an entry.
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 8);
        MaxEntries = maxEntries;
        MaxBytes = maxBytes;
        _entries = new DebugOutputEntry?[Math.Min(16, maxEntries)];
    }

    public int MaxEntries { get; }

    public int MaxBytes { get; }

    /// <summary>Largest <see cref="DebugOutputEntry.Bytes"/> of one entry.</summary>
    public int MaxEntryBytes => Math.Min(MaxBytes, EntryByteLimit);

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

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

    /// <summary>Sequence of the newest entry (0 before any output).</summary>
    public long Latest
    {
        get
        {
            lock (_gate)
            {
                return _latest;
            }
        }
    }

    /// <summary>Entries dropped so far to respect the caps.</summary>
    public long DroppedEntries
    {
        get
        {
            lock (_gate)
            {
                return _latest - _count;
            }
        }
    }

    /// <summary>Sum of <see cref="DebugOutputEntry.Bytes"/> of the dropped entries.</summary>
    public long DroppedBytes
    {
        get
        {
            lock (_gate)
            {
                return _droppedBytes;
            }
        }
    }

    /// <summary>
    /// Appends output as the newest entry (several when it exceeds <see cref="MaxEntryBytes"/>). Empty text is kept
    /// only when it carries a <paramref name="group"/>.
    /// </summary>
    /// <param name="sourceBytes">
    /// What retaining <paramref name="source"/> costs against the byte cap (the size of its JSON). A source of more
    /// than half of <see cref="MaxEntryBytes"/> is not retained.
    /// </param>
    public void Append(
        DebugOutputCategory category,
        string text,
        DebugOutputGroup group = DebugOutputGroup.None,
        Source? source = null,
        int sourceBytes = 0,
        long? line = null,
        long? column = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(sourceBytes);
        if (text.Length == 0 && group == DebugOutputGroup.None)
        {
            return;
        }

        if (source is null)
        {
            sourceBytes = 0;
        }
        else if (sourceBytes > MaxEntryBytes / 2)
        {
            source = null;
            sourceBytes = 0;
        }

        var limit = MaxEntryBytes - sourceBytes;
        lock (_gate)
        {
            var rest = text.AsSpan();
            do
            {
                var (chars, bytes) = Fit(rest, limit);
                var piece = chars == text.Length ? text : rest[..chars].ToString();
                rest = rest[chars..];
                Add(new DebugOutputEntry(++_latest, category, piece, group, !rest.IsEmpty, source, line, column, bytes + sourceBytes));
                group = DebugOutputGroup.None;
            }
            while (!rest.IsEmpty);
        }
    }

    /// <summary>
    /// Entries with sequence &gt; <paramref name="afterSequence"/> (0 reads from the oldest), oldest first: at most
    /// <paramref name="maxEntries"/> and, beyond the first entry, at most <paramref name="maxBytes"/> of
    /// <see cref="DebugOutputEntry.Bytes"/>.
    /// </summary>
    public OperationResult<DebugOutputPage> Read(long afterSequence, int maxEntries, int maxBytes)
    {
        if (maxEntries < 1 || maxBytes < 1)
        {
            return OperationResult<DebugOutputPage>.Failure(ErrorCodes.InvalidArgument, "maxEntries and maxBytes must be at least 1.");
        }

        lock (_gate)
        {
            if (afterSequence < 0 || afterSequence > _latest)
            {
                return OperationResult<DebugOutputPage>.Failure(
                    ErrorCodes.InvalidArgument, $"Cursor {afterSequence} is outside [0, {_latest}].");
            }

            var oldest = _latest - _count + 1;
            var first = Math.Max(afterSequence + 1, oldest);
            var entries = new List<DebugOutputEntry>((int)Math.Min(maxEntries, _latest - first + 1));
            var bytes = 0L;
            for (var sequence = first; sequence <= _latest && entries.Count < maxEntries; sequence++)
            {
                var entry = _entries[(_head + (int)(sequence - oldest)) % _entries.Length]!;
                if (entries.Count > 0 && bytes + entry.Bytes > maxBytes)
                {
                    break;
                }

                bytes += entry.Bytes;
                entries.Add(entry);
            }

            return OperationResult.Success(new DebugOutputPage(
                entries,
                first - 1 + entries.Count,
                Math.Max(0, oldest - 1 - afterSequence),
                _count == 0 ? 0 : oldest,
                _latest,
                _droppedBytes));
        }
    }

    /// <summary>
    /// The longest prefix of <paramref name="text"/> whose UTF-8 size is at most <paramref name="limit"/> (at least
    /// 4, so the prefix of non-empty text is never empty), never ending inside a surrogate pair.
    /// </summary>
    private static (int Chars, int Bytes) Fit(ReadOnlySpan<char> text, int limit)
    {
        // UTF-8 needs at least one byte per UTF-16 unit, so only text this short can fit whole.
        if (text.Length <= limit)
        {
            var total = Encoding.UTF8.GetByteCount(text);
            if (total <= limit)
            {
                return (text.Length, total);
            }
        }

        var chars = 0;
        var bytes = 0;
        while (chars < text.Length)
        {
            var unit = text[chars];
            var width = 1;
            int size;
            if (unit < 0x80)
            {
                size = 1;
            }
            else if (unit < 0x800)
            {
                size = 2;
            }
            else if (char.IsHighSurrogate(unit) && chars + 1 < text.Length && char.IsLowSurrogate(text[chars + 1]))
            {
                width = 2;
                size = 4;
            }
            else
            {
                // Includes a lone surrogate, which UTF-8 encodes as U+FFFD.
                size = 3;
            }

            if (bytes + size > limit)
            {
                break;
            }

            chars += width;
            bytes += size;
        }

        return (chars, bytes);
    }

    private void Add(DebugOutputEntry entry)
    {
        if (_count == MaxEntries)
        {
            DropOldest();
        }
        else if (_count == _entries.Length)
        {
            var grown = new DebugOutputEntry?[(int)Math.Min(_entries.Length * 2L, MaxEntries)];
            for (var i = 0; i < _count; i++)
            {
                grown[i] = _entries[(_head + i) % _entries.Length];
            }

            _entries = grown;
            _head = 0;
        }

        _entries[(_head + _count) % _entries.Length] = entry;
        _count++;
        _retainedBytes += entry.Bytes;

        // One entry never exceeds the byte cap, so the newest always stays.
        while (_retainedBytes > MaxBytes)
        {
            DropOldest();
        }
    }

    private void DropOldest()
    {
        ref var oldest = ref _entries[_head];
        _retainedBytes -= oldest!.Bytes;
        _droppedBytes += oldest.Bytes;
        oldest = null;
        _head = (_head + 1) % _entries.Length;
        _count--;
    }
}
