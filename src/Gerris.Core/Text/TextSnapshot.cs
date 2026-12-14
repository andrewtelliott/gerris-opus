namespace Gerris.Core.Text;

/// <summary>Immutable view of a buffer at one point in time. Reads never copy the whole document.</summary>
public sealed class TextSnapshot
{
    private readonly Node? _root;

    internal TextSnapshot(Node? root) => _root = root;

    internal Node? Root => _root;

    public int Length => _root?.Length ?? 0;

    /// <summary>LF, CRLF and lone CR each end a line; an empty document has one line.</summary>
    public int LineCount => (_root?.Breaks ?? 0) + (_root?.EndsWithCR == true ? 1 : 0) + 1;

    public char this[int offset]
    {
        get
        {
            if ((uint)offset >= (uint)Length)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            var node = _root!;
            while (true)
            {
                var leftLength = node.Left?.Length ?? 0;
                if (offset < leftLength)
                {
                    node = node.Left!;
                    continue;
                }

                offset -= leftLength;
                if (offset < node.Piece.Length)
                {
                    return node.Piece.Chunk[node.Piece.Start + offset];
                }

                offset -= node.Piece.Length;
                node = node.Right!;
            }
        }
    }

    public string GetText() => GetText(0, Length);

    public string GetText(TextRange range) => GetText(range.Start, range.Length);

    /// <summary>Chunk-backed segments covering <paramref name="range"/>, without copying.</summary>
    public IEnumerable<ReadOnlyMemory<char>> EnumerateSegments(TextRange range) => EnumerateSegments(range.Start, range.Length);

    public string GetText(int start, int length)
    {
        CheckRange(start, length);
        return string.Create(length, (this, start), static (span, state) => state.Item1.CopyTo(state.start, span));
    }

    /// <summary>Copies <paramref name="destination"/>.Length characters starting at <paramref name="start"/>.</summary>
    public void CopyTo(int start, Span<char> destination)
    {
        CheckRange(start, destination.Length);
        Copy(_root, start, start + destination.Length, destination);
    }

    /// <summary>Chunk-backed segments covering [start, start + length), without copying.</summary>
    public IEnumerable<ReadOnlyMemory<char>> EnumerateSegments(int start, int length)
    {
        CheckRange(start, length);
        return Segments(start, start + length);
    }

    public int GetLineStart(int line)
    {
        if (line == 0)
        {
            return 0;
        }

        if ((uint)line >= (uint)LineCount)
        {
            throw new ArgumentOutOfRangeException(nameof(line), $"Line {line} is outside [0, {LineCount}).");
        }

        return line <= _root!.Breaks ? FindBreakEnd(_root, line) : Length; // trailing CR at document end
    }

    /// <summary>Line containing <paramref name="offset"/> (0 ≤ offset ≤ Length).</summary>
    public int GetLineIndex(int offset)
    {
        if ((uint)offset > (uint)Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        var count = CountBreakEndsUpTo(_root, offset);
        return offset == Length && _root?.EndsWithCR == true ? count + 1 : count;
    }

    /// <summary>Line start, length without its terminator, and terminator length (0, 1 or 2).</summary>
    public (int Start, int Length, int BreakLength) GetLine(int line)
    {
        var start = GetLineStart(line);
        if (line == LineCount - 1)
        {
            return (start, Length - start, 0);
        }

        var next = GetLineStart(line + 1);
        var breakLength = this[next - 1] == '\n' && next - 2 >= start && this[next - 2] == '\r' ? 2 : 1;
        return (start, next - start - breakLength, breakLength);
    }

    private void CheckRange(int start, int length)
    {
        if (start < 0 || length < 0 || start > Length - length)
        {
            throw new ArgumentOutOfRangeException(nameof(start), $"Range [{start}, {start + length}) is outside [0, {Length}].");
        }
    }

    private static void Copy(Node? node, int start, int end, Span<char> destination)
    {
        while (node is not null && start < end)
        {
            var leftLength = node.Left?.Length ?? 0;
            if (start < leftLength)
            {
                var leftEnd = Math.Min(end, leftLength);
                Copy(node.Left, start, leftEnd, destination[..(leftEnd - start)]);
                destination = destination[(leftEnd - start)..];
                start = leftEnd;
                if (start >= end)
                {
                    return;
                }
            }

            var inPiece = start - leftLength;
            var pieceLength = node.Piece.Length;
            if (inPiece < pieceLength)
            {
                var take = Math.Min(pieceLength - inPiece, end - start);
                node.Piece.Chunk.Span(node.Piece.Start + inPiece, take).CopyTo(destination);
                destination = destination[take..];
                start += take;
                if (start >= end)
                {
                    return;
                }
            }

            var shift = leftLength + pieceLength;
            start -= shift;
            end -= shift;
            node = node.Right;
        }
    }

    private IEnumerable<ReadOnlyMemory<char>> Segments(int start, int end)
    {
        if (start >= end)
        {
            yield break;
        }

        var stack = new Stack<(Node Node, int Offset)>();
        var node = _root;
        var offset = 0;
        while (node is not null)
        {
            var pieceStart = offset + (node.Left?.Length ?? 0);
            if (start < pieceStart)
            {
                stack.Push((node, offset));
                node = node.Left;
            }
            else if (start < pieceStart + node.Piece.Length)
            {
                stack.Push((node, offset));
                break;
            }
            else
            {
                offset = pieceStart + node.Piece.Length;
                node = node.Right;
            }
        }

        while (stack.Count > 0)
        {
            var (current, currentOffset) = stack.Pop();
            var pieceStart = currentOffset + (current.Left?.Length ?? 0);
            if (pieceStart >= end)
            {
                yield break;
            }

            var from = Math.Max(start, pieceStart);
            var to = Math.Min(end, pieceStart + current.Piece.Length);
            if (to > from)
            {
                yield return current.Piece.Chunk.Memory(current.Piece.Start + (from - pieceStart), to - from);
            }

            var right = current.Right;
            var rightOffset = pieceStart + current.Piece.Length;
            while (right is not null)
            {
                stack.Push((right, rightOffset));
                right = right.Left;
            }
        }
    }

    /// <summary>End position of the k-th break (1 ≤ k ≤ node.Breaks).</summary>
    private static int FindBreakEnd(Node node, int k)
    {
        var offset = 0;
        while (true)
        {
            var left = node.Left;
            var leftBreaks = left?.Breaks ?? 0;
            var leftLength = left?.Length ?? 0;
            if (k <= leftBreaks)
            {
                node = left!;
                continue;
            }

            k -= leftBreaks;
            if (left is not null && left.EndsWithCR && !node.Piece.StartsWithLF)
            {
                if (k == 1)
                {
                    return offset + leftLength;
                }

                k--;
            }

            if (k <= node.Piece.Breaks)
            {
                return offset + leftLength + node.Piece.FindBreakEnd(k);
            }

            k -= node.Piece.Breaks;
            var right = node.Right!;
            if (node.Piece.EndsWithCR && !right.StartsWithLF)
            {
                if (k == 1)
                {
                    return offset + leftLength + node.Piece.Length;
                }

                k--;
            }

            offset += leftLength + node.Piece.Length;
            node = right;
        }
    }

    /// <summary>Breaks inside the subtree whose end position is ≤ offset.</summary>
    private static int CountBreakEndsUpTo(Node? node, int offset)
    {
        var count = 0;
        while (node is not null)
        {
            var left = node.Left;
            var leftLength = left?.Length ?? 0;
            var leftBoundary = left is not null && left.EndsWithCR && !node.Piece.StartsWithLF;
            if (offset <= leftLength)
            {
                if (offset == leftLength && leftBoundary)
                {
                    count++;
                }

                node = left;
                continue;
            }

            count += (left?.Breaks ?? 0) + (leftBoundary ? 1 : 0);
            offset -= leftLength;
            var pieceLength = node.Piece.Length;
            var rightBoundary = node.Right is not null && node.Piece.EndsWithCR && !node.Right.StartsWithLF;
            if (offset <= pieceLength)
            {
                count += node.Piece.CountBreakEndsUpTo(offset);
                return offset == pieceLength && rightBoundary ? count + 1 : count;
            }

            count += node.Piece.Breaks + (rightBoundary ? 1 : 0);
            offset -= pieceLength;
            node = node.Right;
        }

        return count;
    }
}
