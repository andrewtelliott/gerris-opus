namespace Gerris.Core.Text;

/// <summary>A contiguous range of one chunk. Never empty.</summary>
internal readonly struct Piece
{
    public readonly TextChunk Chunk;
    public readonly int Start;
    public readonly int Length;

    /// <summary>In-piece line breaks (excludes a CR on the last position; the tree decides that one).</summary>
    public readonly int Breaks;

    public readonly bool StartsWithLF;
    public readonly bool EndsWithCR;

    public Piece(TextChunk chunk, int start, int length)
    {
        Chunk = chunk;
        Start = start;
        Length = length;
        Breaks = chunk.CountBreaks(start, start + length, start + length);
        StartsWithLF = chunk[start] == '\n';
        EndsWithCR = chunk[start + length - 1] == '\r';
    }

    public int End => Start + Length;

    /// <summary>In-piece breaks whose end (position after the break) is &lt;= <paramref name="x"/> (relative).</summary>
    public int CountBreakEndsUpTo(int x) => x <= 0 ? 0 : Chunk.CountBreaks(Start, Start + x, End);

    /// <summary>Relative end position of the k-th (1-based) in-piece break.</summary>
    public int FindBreakEnd(int k)
    {
        int lo = 1, hi = Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (CountBreakEndsUpTo(mid) >= k)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }
}

/// <summary>
/// Immutable AVL node over pieces. Every edit path-copies O(log n) nodes, so any root is a stable snapshot.
/// Subtree <see cref="Breaks"/> counts breaks inside the subtree, including CR|LF boundaries between
/// pieces, but excluding a CR on the subtree's last position (its meaning depends on what follows).
/// </summary>
internal sealed class Node
{
    public readonly Node? Left;
    public readonly Node? Right;
    public readonly Piece Piece;
    public readonly int Height;
    public readonly int Length;
    public readonly int Breaks;
    public readonly int PieceCount;
    public readonly bool StartsWithLF;
    public readonly bool EndsWithCR;

    public Node(Node? left, Piece piece, Node? right)
    {
        Left = left;
        Piece = piece;
        Right = right;
        Height = 1 + Math.Max(left?.Height ?? 0, right?.Height ?? 0);
        Length = (left?.Length ?? 0) + piece.Length + (right?.Length ?? 0);
        PieceCount = (left?.PieceCount ?? 0) + 1 + (right?.PieceCount ?? 0);
        var breaks = piece.Breaks;
        if (left is not null)
        {
            breaks += left.Breaks + (left.EndsWithCR && !piece.StartsWithLF ? 1 : 0);
        }

        if (right is not null)
        {
            breaks += right.Breaks + (piece.EndsWithCR && !right.StartsWithLF ? 1 : 0);
        }

        Breaks = breaks;
        StartsWithLF = left?.StartsWithLF ?? piece.StartsWithLF;
        EndsWithCR = right?.EndsWithCR ?? piece.EndsWithCR;
    }
}

/// <summary>Join-based persistent AVL operations (Blelloch et al., "Just Join for Parallel Ordered Sets").</summary>
internal static class PieceTree
{
    private static int H(Node? n) => n?.Height ?? 0;

    public static Node Join(Node? left, Piece piece, Node? right)
    {
        var hl = H(left);
        var hr = H(right);
        if (hl > hr + 1)
        {
            return JoinRight(left!, piece, right);
        }

        if (hr > hl + 1)
        {
            return JoinLeft(left, piece, right!);
        }

        return new Node(left, piece, right);
    }

    public static Node? Concat(Node? left, Node? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null)
        {
            return left;
        }

        var (rest, last) = SplitLast(left);
        return Join(rest, last, right);
    }

    /// <summary>Splits into [0, offset) and [offset, Length), splitting a piece if needed.</summary>
    public static (Node? Left, Node? Right) Split(Node? node, int offset)
    {
        if (node is null)
        {
            return (null, null);
        }

        var leftLength = node.Left?.Length ?? 0;
        if (offset <= leftLength)
        {
            var (a, b) = Split(node.Left, offset);
            return (a, Join(b, node.Piece, node.Right));
        }

        var inPiece = offset - leftLength;
        if (inPiece >= node.Piece.Length)
        {
            var (a, b) = Split(node.Right, inPiece - node.Piece.Length);
            return (Join(node.Left, node.Piece, a), b);
        }

        var piece = node.Piece;
        var head = new Piece(piece.Chunk, piece.Start, inPiece);
        var tail = new Piece(piece.Chunk, piece.Start + inPiece, piece.Length - inPiece);
        return (Join(node.Left, head, null), Join(null, tail, node.Right));
    }

    public static (Node? Front, Piece Last) SplitLast(Node node)
    {
        if (node.Right is null)
        {
            return (node.Left, node.Piece);
        }

        var (rest, last) = SplitLast(node.Right);
        return (Join(node.Left, node.Piece, rest), last);
    }

    public static Node? Build(IReadOnlyList<Piece> pieces, int lo, int hi)
    {
        if (lo >= hi)
        {
            return null;
        }

        var mid = (lo + hi) >>> 1;
        return new Node(Build(pieces, lo, mid), pieces[mid], Build(pieces, mid + 1, hi));
    }

    private static Node JoinRight(Node left, Piece piece, Node? right)
    {
        var child = left.Right;
        if (H(child) <= H(right) + 1)
        {
            var joined = new Node(child, piece, right);
            if (joined.Height <= H(left.Left) + 1)
            {
                return new Node(left.Left, left.Piece, joined);
            }

            return RotateLeft(new Node(left.Left, left.Piece, RotateRight(joined)));
        }

        var deeper = JoinRight(child!, piece, right);
        var result = new Node(left.Left, left.Piece, deeper);
        return deeper.Height <= H(left.Left) + 1 ? result : RotateLeft(result);
    }

    private static Node JoinLeft(Node? left, Piece piece, Node right)
    {
        var child = right.Left;
        if (H(child) <= H(left) + 1)
        {
            var joined = new Node(left, piece, child);
            if (joined.Height <= H(right.Right) + 1)
            {
                return new Node(joined, right.Piece, right.Right);
            }

            return RotateRight(new Node(RotateLeft(joined), right.Piece, right.Right));
        }

        var deeper = JoinLeft(left, piece, child!);
        var result = new Node(deeper, right.Piece, right.Right);
        return deeper.Height <= H(right.Right) + 1 ? result : RotateRight(result);
    }

    private static Node RotateLeft(Node node)
    {
        var right = node.Right!;
        return new Node(new Node(node.Left, node.Piece, right.Left), right.Piece, right.Right);
    }

    private static Node RotateRight(Node node)
    {
        var left = node.Left!;
        return new Node(left.Left, left.Piece, new Node(left.Right, node.Piece, node.Right));
    }
}
