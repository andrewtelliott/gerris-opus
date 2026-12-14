namespace Gerris.Core.Text;

/// <summary>
/// Mutable piece-tree text buffer (single writer). Each edit publishes a new immutable root, so
/// <see cref="Snapshot"/> values are safe to read from any thread and never change.
/// </summary>
public sealed class TextBuffer
{
    internal const int LoadChunkChars = 64 * 1024;
    private const int AppendChunkChars = 16 * 1024;

    private Node? _root;
    private TextSnapshot? _snapshot;
    private TextChunk? _appendChunk;

    // Typing coalescing: an insert right after the previous insert extends its piece instead of adding one.
    private int _coalesceOffset = -1;
    private TextChunk? _coalesceChunk;
    private int _coalesceChunkEnd;

    public TextBuffer()
    {
    }

    private TextBuffer(Node? root) => _root = root;

    /// <summary>A new buffer starting at <paramref name="snapshot"/>'s text; O(1) because the tree is persistent.</summary>
    public static TextBuffer Fork(TextSnapshot snapshot) => new(snapshot.Root);

    public int Length => _root?.Length ?? 0;

    /// <summary>Number of pieces in the current tree (diagnostics and benchmarks).</summary>
    public int PieceCount => _root?.PieceCount ?? 0;

    public TextSnapshot Snapshot => _snapshot ??= new TextSnapshot(_root);

    public static TextBuffer FromText(ReadOnlySpan<char> text)
    {
        var pieces = new List<Piece>(text.Length / LoadChunkChars + 1);
        var position = 0;
        while (position < text.Length)
        {
            var length = Math.Min(LoadChunkChars, text.Length - position);
            if (text[position + length - 1] == '\r' && position + length < text.Length && text[position + length] == '\n')
            {
                length++; // never split a CRLF pair across load chunks
            }

            var chunk = TextChunk.FromText(text.Slice(position, length));
            pieces.Add(new Piece(chunk, 0, length));
            position += length;
        }

        return new TextBuffer(PieceTree.Build(pieces, 0, pieces.Count));
    }

    /// <summary>Streams text into 64K-char immutable chunks without materializing one large string.</summary>
    public static TextBuffer Load(TextReader reader)
    {
        var pieces = new List<Piece>();
        var block = new char[LoadChunkChars + 1];
        while (true)
        {
            var read = reader.ReadBlock(block, 0, LoadChunkChars);
            if (read == 0)
            {
                break;
            }

            if (block[read - 1] == '\r' && reader.Peek() == '\n')
            {
                block[read++] = (char)reader.Read();
            }

            pieces.Add(new Piece(TextChunk.FromText(block.AsSpan(0, read)), 0, read));
        }

        return new TextBuffer(PieceTree.Build(pieces, 0, pieces.Count));
    }

    public void Insert(int offset, ReadOnlySpan<char> text) => Replace(offset, 0, text);

    public void Delete(int offset, int length) => Replace(offset, length, []);

    public void Replace(int offset, int deleteLength, ReadOnlySpan<char> insert)
    {
        var length = Length;
        if ((uint)offset > (uint)length || deleteLength < 0 || offset + deleteLength > length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), $"Range [{offset}, {offset + deleteLength}) is outside [0, {length}].");
        }

        if (deleteLength == 0 && insert.IsEmpty)
        {
            return;
        }

        var (before, rest) = PieceTree.Split(_root, offset);
        var after = deleteLength == 0 ? rest : PieceTree.Split(rest, deleteLength).Right;

        if (insert.IsEmpty)
        {
            Publish(PieceTree.Concat(before, after));
            _coalesceOffset = -1;
            return;
        }

        if (deleteLength == 0 && before is not null && offset == _coalesceOffset && TryExtend(before, after, insert))
        {
            return;
        }

        if (_appendChunk is null || !_appendChunk.CanAppend(insert.Length))
        {
            _appendChunk = TextChunk.CreateAppendable(Math.Max(AppendChunkChars, insert.Length));
        }

        var start = _appendChunk.Append(insert);
        Publish(PieceTree.Join(before, new Piece(_appendChunk, start, insert.Length), after));
        _coalesceOffset = offset + insert.Length;
        _coalesceChunk = _appendChunk;
        _coalesceChunkEnd = start + insert.Length;
    }

    private bool TryExtend(Node before, Node? after, ReadOnlySpan<char> insert)
    {
        var chunk = _coalesceChunk;
        if (chunk is null || chunk != _appendChunk || chunk.Length != _coalesceChunkEnd || !chunk.CanAppend(insert.Length))
        {
            return false;
        }

        var (rest, last) = PieceTree.SplitLast(before);
        if (last.Chunk != chunk || last.End != _coalesceChunkEnd)
        {
            return false;
        }

        chunk.Append(insert);
        Publish(PieceTree.Join(rest, new Piece(chunk, last.Start, last.Length + insert.Length), after));
        _coalesceOffset += insert.Length;
        _coalesceChunkEnd += insert.Length;
        return true;
    }

    private void Publish(Node? root)
    {
        Volatile.Write(ref _root, root);
        _snapshot = null;
    }
}
