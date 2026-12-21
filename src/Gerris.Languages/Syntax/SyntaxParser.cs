using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using TreeSitter;
using static Gerris.Languages.Syntax.TreeSitterNative;

namespace Gerris.Languages.Syntax;

/// <summary>
/// A parsed document. It owns the native tree and a lease on its grammar: disposing it deletes the tree and lets
/// the grammar unload when nothing else uses it. Nodes are views into the native tree and must not be used after
/// <see cref="Dispose"/>.
/// </summary>
public sealed class SyntaxTree : IDisposable
{
    private readonly GrammarLease _grammar;
    private readonly nint _handle;
    private Tree? _tree;

    /// <param name="tree">The binding's view of <paramref name="handle"/>; it owns the native tree.</param>
    /// <param name="handle">The native <c>TSTree*</c>.</param>
    /// <param name="grammar">The lease that keeps the tree's grammar loaded.</param>
    /// <param name="snapshot">The text the tree was parsed from.</param>
    internal SyntaxTree(Tree tree, nint handle, GrammarLease grammar, TextSnapshot snapshot)
    {
        _tree = tree;
        _handle = handle;
        _grammar = grammar;
        Snapshot = snapshot;
    }

    public string GrammarId => _grammar.GrammarId;

    public bool IsDisposed => _tree is null;

    /// <exception cref="ObjectDisposedException">The tree was disposed.</exception>
    public Node Root => Tree.RootNode;

    /// <summary>The binding's tree; offsets are UTF-16 code units, the same as <see cref="TextSnapshot"/> offsets.</summary>
    internal Tree Tree => _tree ?? throw new ObjectDisposedException(nameof(SyntaxTree));

    /// <summary>The text this tree was parsed from. Snapshots are immutable, so it stays valid after the tree is disposed.</summary>
    internal TextSnapshot Snapshot { get; }

    /// <summary>The text this tree was parsed from, as the string the parse read. Shared with the tree; not copied.</summary>
    /// <exception cref="ObjectDisposedException">The tree was disposed.</exception>
    internal string Text => Tree.Source;

    /// <summary>
    /// A native copy (<c>ts_tree_copy</c>: constant time, the nodes are shared and reference counted) that may be
    /// edited and used on another thread without affecting this tree. The caller deletes it with <c>ts_tree_delete</c>
    /// and keeps the grammar loaded for as long as it lives.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The tree was disposed.</exception>
    internal nint CopyNative()
    {
        var tree = Tree;
        var copy = ts_tree_copy(_handle);
        GC.KeepAlive(tree);
        return copy;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _tree, null) is { } tree)
        {
            tree.Dispose();
            _grammar.Dispose();
        }
    }
}

/// <summary>One step of a chain of changes: <paramref name="Change"/> leads from the text <paramref name="Before"/> to the next step's text.</summary>
internal readonly record struct SyntaxChangeStep(DocumentChange Change, TextSnapshot Before);

/// <summary>
/// Parses document snapshots with Tree-sitter on the thread pool, from scratch (<see cref="ParseAsync"/>) or reusing
/// the previous tree (<see cref="ReparseAsync"/>). The grammar is leased from the <see cref="GrammarStore"/> for the
/// lifetime of the resulting <see cref="SyntaxTree"/>.
/// </summary>
/// <param name="grammars">Where grammars come from.</param>
/// <param name="maxLength">
/// Longest snapshot (UTF-16 code units) that is parsed; the parser needs the text as one string, so larger documents
/// are refused with <see cref="ErrorCodes.LimitExceeded"/> (large-file mode has no syntax tree, G-011).
/// </param>
public sealed class SyntaxParser(GrammarStore grammars, int maxLength = SyntaxParser.DefaultMaxLength)
{
    /// <summary>Matches the large-file threshold of document loading (8 MiB).</summary>
    public const int DefaultMaxLength = 8 * 1024 * 1024;

    /// <summary><c>details.reason</c> of <see cref="ReparseAsync"/> when the change does not connect the previous tree to the snapshot.</summary>
    public const string ChangeMismatch = "change_mismatch";

    private int _nativeParseCount;

    /// <summary>Test observation: the number of native parses started. A request refused before it reaches the native parser does not count.</summary>
    internal int NativeParseCount => Volatile.Read(ref _nativeParseCount);

    /// <summary>
    /// Parses <paramref name="snapshot"/> from scratch, off the calling thread. Never throws for cancellation: a
    /// request cancelled before or while parsing completes with <see cref="ErrorCodes.Cancelled"/> (the native parse
    /// is interrupted, and <c>details.offset</c> says how far it got). The caller disposes the returned tree.
    /// </summary>
    public Task<OperationResult<SyntaxTree>> ParseAsync(string grammarId, TextSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Task.Run(() => Parse(grammarId, snapshot, cancellationToken), CancellationToken.None);
    }

    /// <summary>
    /// Parses <paramref name="snapshot"/> incrementally, off the calling thread: <paramref name="change"/> must lead
    /// from the text <paramref name="previous"/> was parsed from to <paramref name="snapshot"/>, and everything the
    /// change did not touch is reused from <paramref name="previous"/> instead of being parsed again. The resulting
    /// tree is the one a parse from scratch produces.
    /// <para>
    /// <paramref name="previous"/> is neither modified nor consumed. Before this method returns it takes a native copy
    /// of the tree (constant time; nodes are shared and reference counted) and its own grammar lease, and the edits
    /// are applied to that copy. The caller may therefore keep reading <paramref name="previous"/>, or dispose it,
    /// as soon as this method has returned, and disposes the returned tree separately. Like every use of a tree, the
    /// call itself must not race with <see cref="SyntaxTree.Dispose"/> of <paramref name="previous"/>.
    /// </para>
    /// <para>
    /// Failures are those of <see cref="ParseAsync"/> (cancellation never throws), plus
    /// <see cref="ErrorCodes.InvalidArgument"/> with <c>reason = change_mismatch</c> when the edits are not sorted
    /// and disjoint, lie outside the previous text, or do not produce a text of the snapshot's length (for example
    /// a change of another version); parse from scratch then. <paramref name="previous"/> must come from a parser
    /// that shares this parser's <see cref="GrammarStore"/>.
    /// </para>
    /// </summary>
    /// <exception cref="ObjectDisposedException"><paramref name="previous"/> was disposed.</exception>
    public Task<OperationResult<SyntaxTree>> ReparseAsync(SyntaxTree previous, DocumentChange change, TextSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(snapshot);

        return ReparseAsync(previous, [new SyntaxChangeStep(change, previous.Snapshot)], snapshot, cancellationToken);
    }

    /// <summary>
    /// Parses <paramref name="snapshot"/> incrementally from a chain of changes: <paramref name="steps"/> lead from the
    /// text of <paramref name="previous"/> through every intermediate text to <paramref name="snapshot"/>, in order. The
    /// edits of all steps are applied to one native copy of <paramref name="previous"/> and the tree is parsed once. The
    /// caller must not change <paramref name="steps"/> while the request is pending. Same contract as the single-change
    /// overload; a step that does not connect to the next (or to <paramref name="snapshot"/>) is <c>change_mismatch</c>.
    /// </summary>
    internal Task<OperationResult<SyntaxTree>> ReparseAsync(SyntaxTree previous, IReadOnlyList<SyntaxChangeStep> steps, TextSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(snapshot);

        var oldTree = previous.CopyNative();
        var acquired = grammars.Acquire(previous.GrammarId);
        if (!acquired.IsSuccess)
        {
            ts_tree_delete(oldTree);
            return Task.FromResult(OperationResult<SyntaxTree>.Failure(acquired.Error));
        }

        var grammar = acquired.Value;
        return Task.Run(() => Reparse(grammar, oldTree, steps, snapshot, cancellationToken), CancellationToken.None);
    }

    private OperationResult<SyntaxTree> Parse(string grammarId, TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (Refuse(snapshot, cancellationToken) is { } refusal)
        {
            return OperationResult<SyntaxTree>.Failure(refusal);
        }

        var acquired = grammars.Acquire(grammarId);
        if (!acquired.IsSuccess)
        {
            return OperationResult<SyntaxTree>.Failure(acquired.Error);
        }

        return Parse(acquired.Value, oldTree: 0, snapshot, cancellationToken);
    }

    /// <summary>Owns <paramref name="grammar"/> and <paramref name="oldTree"/>, the private copy of the previous tree.</summary>
    private OperationResult<SyntaxTree> Reparse(
        GrammarLease grammar, nint oldTree, IReadOnlyList<SyntaxChangeStep> steps, TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            var refusal = Refuse(snapshot, cancellationToken);
            for (var i = 0; refusal is null && i < steps.Count; i++)
            {
                var newLength = i + 1 < steps.Count ? steps[i + 1].Before.Length : snapshot.Length;
                // A cancelled request stops between steps, not only before the native parse.
                refusal = ApplyEdits(oldTree, steps[i].Before, steps[i].Change.Edits, newLength) ?? Refuse(snapshot, cancellationToken);
            }
            if (refusal is not null)
            {
                grammar.Dispose();
                return OperationResult<SyntaxTree>.Failure(refusal);
            }

            return Parse(grammar, oldTree, snapshot, cancellationToken);
        }
        finally
        {
            ts_tree_delete(oldTree);
        }
    }

    /// <summary>The reason not to parse <paramref name="snapshot"/> at all, if there is one.</summary>
    private OperationError? Refuse(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new OperationError(ErrorCodes.Cancelled, "Parsing was cancelled before it started.");
        }

        if (snapshot.Length > maxLength)
        {
            return new OperationError(ErrorCodes.LimitExceeded,
                $"The document has {snapshot.Length:N0} characters; documents longer than {maxLength:N0} are not parsed.",
                new Dictionary<string, string> { ["length"] = snapshot.Length.ToString(CultureInfo.InvariantCulture) });
        }

        return null;
    }

    /// <summary>
    /// Tells <paramref name="tree"/> (parsed from <paramref name="oldText"/>) about <paramref name="edits"/> with
    /// <c>ts_tree_edit</c>, so that its nodes sit where they are in the new text and the edited ones are marked.
    /// <para>
    /// The edits are in old coordinates, sorted and disjoint, while each <c>ts_tree_edit</c> speaks about the tree as
    /// the edits before it left it. They are therefore applied first to last with a running shift: an edit's
    /// position in the partly edited tree is its old offset plus the length change of the edits before it, and its
    /// point continues from the end point of the previous edit over the unchanged old text in between. One pass over
    /// the old text, read segment by segment from its snapshot, so no intermediate text is materialised.
    /// </para>
    /// <para>
    /// Units are Tree-sitter's for UTF-16 input (<c>lexer.c</c>, core 0.26): a byte offset is two per code unit, a
    /// row ends at <c>\n</c> only (a <c>\r</c> is an ordinary character of its row), and a column is the byte offset
    /// within the row.
    /// </para>
    /// </summary>
    /// <returns>Null when the tree was edited; the error, with the tree untouched, when the edits do not fit.</returns>
    internal static unsafe OperationError? ApplyEdits(nint tree, TextSnapshot before, IReadOnlyList<TextEdit> edits, int newLength)
    {
        if (!Connects(edits, before.Length, newLength))
        {
            return new OperationError(ErrorCodes.InvalidArgument,
                "The change does not lead from the text of the previous tree to the snapshot; parse the snapshot from scratch.",
                new Dictionary<string, string> { ["reason"] = ChangeMismatch });
        }

        var oldEnd = 0; // end of the previous edit in the old text
        var shift = 0; // new offset minus old offset for everything after the previous edit
        var point = default(TSPoint); // where oldEnd is in the partly edited text
        for (var i = 0; i < edits.Count; i++)
        {
            var range = edits[i].Range;
            var newText = edits[i].NewText;
            var start = Advance(point, before, oldEnd, range.Start - oldEnd);
            var edit = new TSInputEdit
            {
                StartByte = (uint)(range.Start + shift) * sizeof(char),
                OldEndByte = (uint)(range.End + shift) * sizeof(char),
                NewEndByte = (uint)(range.Start + shift + newText.Length) * sizeof(char),
                StartPoint = start,
                OldEndPoint = Advance(start, before, range.Start, range.Length),
                NewEndPoint = Advance(start, newText),
            };
            ts_tree_edit(tree, &edit);

            oldEnd = range.End;
            shift += newText.Length - range.Length;
            point = edit.NewEndPoint;
        }

        return null;
    }

    /// <summary>True when the edits are sorted, disjoint, inside the old text and turn its length into <paramref name="newLength"/>.</summary>
    private static bool Connects(IReadOnlyList<TextEdit> edits, int oldLength, int newLength)
    {
        long length = oldLength;
        var end = 0;
        for (var i = 0; i < edits.Count; i++)
        {
            var range = edits[i].Range;
            if (range.Start < end || range.End > oldLength)
            {
                return false;
            }

            end = range.End;
            length += edits[i].NewText.Length - range.Length;
        }

        return length == newLength;
    }

    /// <summary>
    /// The point reached from <paramref name="point"/> after reading the <paramref name="length"/> characters of
    /// <paramref name="text"/> from <paramref name="start"/>. Walks the rope's segments: nothing is copied.
    /// </summary>
    private static TSPoint Advance(TSPoint point, TextSnapshot text, int start, int length)
    {
        foreach (var segment in text.EnumerateSegments(start, length))
        {
            point = Advance(point, segment.Span);
        }

        return point;
    }

    /// <summary>The point reached from <paramref name="point"/> after reading <paramref name="text"/>.</summary>
    private static TSPoint Advance(TSPoint point, ReadOnlySpan<char> text)
    {
        var lastBreak = text.LastIndexOf('\n');
        return lastBreak < 0
            ? new TSPoint { Row = point.Row, Column = point.Column + (uint)text.Length * sizeof(char) }
            : new TSPoint { Row = point.Row + (uint)text.Count('\n'), Column = (uint)(text.Length - lastBreak - 1) * sizeof(char) };
    }

    /// <summary>
    /// Parses <paramref name="snapshot"/>, reusing the unchanged parts of <paramref name="oldTree"/> (already edited
    /// to match the snapshot; 0 parses from scratch). Owns <paramref name="grammar"/>: the lease moves into the
    /// resulting tree or is released; <paramref name="oldTree"/> stays the caller's.
    /// </summary>
    private unsafe OperationResult<SyntaxTree> Parse(GrammarLease grammar, nint oldTree, TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        var parser = ts_parser_new();
        var context = new ParseContext(cancellationToken);
        var handle = GCHandle.Alloc(context);
        SyntaxTree? result = null;
        try
        {
            if (ts_parser_set_language(parser, grammar.Pointer) == 0)
            {
                return OperationResult<SyntaxTree>.Failure(ErrorCodes.Unsupported,
                    $"Grammar '{grammar.GrammarId}' was built for a Tree-sitter ABI version this build does not support.");
            }

            var text = snapshot.GetText();
            nint tree;
            Interlocked.Increment(ref _nativeParseCount);
            fixed (char* characters = text)
            {
                context.Text = (byte*)characters;
                context.ByteLength = (uint)text.Length * sizeof(char);
                var payload = (void*)GCHandle.ToIntPtr(handle);
                tree = ts_parser_parse_with_options(
                    parser,
                    oldTree,
                    new TSInput { Payload = payload, Read = &Read, Encoding = EncodingUtf16LittleEndian },
                    new TSParseOptions { Payload = payload, ProgressCallback = &Progress });
            }

            if (tree == 0)
            {
                return OperationResult<SyntaxTree>.Failure(ErrorCodes.Cancelled, "Parsing was cancelled.",
                    new Dictionary<string, string>
                    {
                        ["offset"] = (context.StoppedAtByte / sizeof(char)).ToString(CultureInfo.InvariantCulture),
                        ["length"] = text.Length.ToString(CultureInfo.InvariantCulture),
                    });
            }

            result = new SyntaxTree(NewTree(tree, text), tree, grammar, snapshot);
            return OperationResult.Success(result);
        }
        finally
        {
            ts_parser_delete(parser);
            handle.Free();
            if (result is null)
            {
                grammar.Dispose();
            }
        }
    }

    /// <summary><c>TSInput.read</c>: the text is one pinned UTF-16 buffer, so everything after the offset is returned at once.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe byte* Read(void* payload, uint byteIndex, TSPoint position, uint* bytesRead)
    {
        var context = (ParseContext)GCHandle.FromIntPtr((nint)payload).Target!;
        var offset = Math.Min(byteIndex, context.ByteLength);
        *bytesRead = context.ByteLength - offset;
        return context.Text + offset;
    }

    /// <summary><c>TSParseOptions.progress_callback</c>: returning non-zero makes the parser stop and return no tree.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe byte Progress(TSParseState* state)
    {
        var context = (ParseContext)GCHandle.FromIntPtr((nint)state->Payload).Target!;
        if (!context.Cancellation.IsCancellationRequested)
        {
            return 0;
        }

        context.StoppedAtByte = state->CurrentByteOffset;
        return 1;
    }

    /// <summary>
    /// TreeSitter.DotNet 1.3.0 keeps <c>Tree(IntPtr self, string source)</c> internal; this is the one place Gerris
    /// reaches past the binding's public API (statically bound, no reflection). The tree takes ownership of the pointer.
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern Tree NewTree(nint self, string source);

    private sealed unsafe class ParseContext(CancellationToken cancellation)
    {
        public CancellationToken Cancellation => cancellation;

        public byte* Text;

        public uint ByteLength;

        public uint StoppedAtByte;
    }
}
