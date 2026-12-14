namespace Gerris.Core.Text;

/// <summary>
/// Append-only UTF-16 storage with sorted indexes of LF, CR and CRLF positions.
/// Characters below <see cref="Length"/> never change, so immutable snapshots can read them while the
/// single writer appends. Line-break semantics: LF, CRLF and lone CR each end a line.
/// </summary>
internal sealed class TextChunk
{
    private readonly char[] _chars;
    private readonly PositionList _lf = new();
    private readonly PositionList _cr = new();
    private readonly PositionList _crlf = new(); // positions p with chars[p] == '\r' && chars[p + 1] == '\n'
    private int _length;

    private TextChunk(char[] chars) => _chars = chars;

    public int Length => Volatile.Read(ref _length);

    public int Capacity => _chars.Length;

    public char this[int index] => _chars[index];

    /// <summary>Immutable chunk holding exactly <paramref name="text"/>.</summary>
    public static TextChunk FromText(ReadOnlySpan<char> text)
    {
        var chunk = new TextChunk(text.ToArray());
        chunk.Index(0, text.Length);
        chunk._lf.Trim();
        chunk._cr.Trim();
        chunk._crlf.Trim();
        chunk._length = text.Length;
        return chunk;
    }

    public static TextChunk CreateAppendable(int capacity) => new(new char[capacity]);

    public bool CanAppend(int count) => _chars.Length - _length >= count;

    /// <summary>Appends text (single writer only) and returns its start position.</summary>
    public int Append(ReadOnlySpan<char> text)
    {
        var start = _length;
        text.CopyTo(_chars.AsSpan(start));
        Index(start, text.Length);
        Volatile.Write(ref _length, start + text.Length);
        return start;
    }

    public ReadOnlySpan<char> Span(int start, int length) => _chars.AsSpan(start, length);

    public ReadOnlyMemory<char> Memory(int start, int length) => _chars.AsMemory(start, length);

    /// <summary>
    /// Number of line-break characters at positions q in [start, end): every LF, plus every CR with
    /// q &lt; pieceEnd - 1 that is not followed by LF (a CR on the last position of a piece is decided by the tree).
    /// </summary>
    public int CountBreaks(int start, int end, int pieceEnd)
    {
        var count = _lf.CountInRange(start, end);
        var crEnd = Math.Min(end, pieceEnd - 1);
        if (crEnd > start)
        {
            count += _cr.CountInRange(start, crEnd) - _crlf.CountInRange(start, crEnd);
        }

        return count;
    }

    private void Index(int start, int count)
    {
        var span = _chars.AsSpan(start, count);
        var position = 0;
        while (position < span.Length)
        {
            var found = span[position..].IndexOfAny('\r', '\n');
            if (found < 0)
            {
                break;
            }

            var absolute = start + position + found;
            if (_chars[absolute] == '\n')
            {
                _lf.Add(absolute);
                if (absolute > 0 && _chars[absolute - 1] == '\r')
                {
                    _crlf.Add(absolute - 1);
                }
            }
            else
            {
                _cr.Add(absolute);
            }

            position += found + 1;
        }
    }

    /// <summary>Sorted, append-only int list readable without locks by snapshot readers.</summary>
    private sealed class PositionList
    {
        private int[] _items = new int[4];
        private int _count;

        public void Add(int value)
        {
            if (_count == _items.Length)
            {
                var grown = new int[_items.Length * 2];
                Array.Copy(_items, grown, _count);
                Volatile.Write(ref _items, grown);
            }

            _items[_count] = value;
            Volatile.Write(ref _count, _count + 1);
        }

        public void Trim()
        {
            if (_items.Length != _count)
            {
                Array.Resize(ref _items, _count);
            }
        }

        /// <summary>Number of values v with lo &lt;= v &lt; hi.</summary>
        public int CountInRange(int lo, int hi)
        {
            var count = Volatile.Read(ref _count);
            var items = Volatile.Read(ref _items);
            return LowerBound(items, count, hi) - LowerBound(items, count, lo);
        }

        private static int LowerBound(int[] items, int count, int value)
        {
            int lo = 0, hi = count;
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                if (items[mid] < value)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }
    }
}
