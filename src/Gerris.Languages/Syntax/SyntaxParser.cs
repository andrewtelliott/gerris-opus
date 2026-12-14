using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    private Tree? _tree;

    internal SyntaxTree(Tree tree, GrammarLease grammar)
    {
        _tree = tree;
        _grammar = grammar;
    }

    public string GrammarId => _grammar.GrammarId;

    public bool IsDisposed => _tree is null;

    /// <exception cref="ObjectDisposedException">The tree was disposed.</exception>
    public Node Root => Tree.RootNode;

    /// <summary>The binding's tree; offsets are UTF-16 code units, the same as <see cref="TextSnapshot"/> offsets.</summary>
    internal Tree Tree => _tree ?? throw new ObjectDisposedException(nameof(SyntaxTree));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _tree, null) is { } tree)
        {
            tree.Dispose();
            _grammar.Dispose();
        }
    }
}

/// <summary>
/// Parses document snapshots with Tree-sitter on the thread pool. The grammar is leased from the
/// <see cref="GrammarStore"/> for the lifetime of the resulting <see cref="SyntaxTree"/>.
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

    private unsafe OperationResult<SyntaxTree> Parse(string grammarId, TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResult<SyntaxTree>.Failure(ErrorCodes.Cancelled, "Parsing was cancelled before it started.");
        }

        if (snapshot.Length > maxLength)
        {
            return OperationResult<SyntaxTree>.Failure(ErrorCodes.LimitExceeded,
                $"The document has {snapshot.Length:N0} characters; documents longer than {maxLength:N0} are not parsed.",
                new Dictionary<string, string> { ["length"] = snapshot.Length.ToString(CultureInfo.InvariantCulture) });
        }

        var acquired = grammars.Acquire(grammarId);
        if (!acquired.IsSuccess)
        {
            return OperationResult<SyntaxTree>.Failure(acquired.Error);
        }

        var grammar = acquired.Value;
        var parser = ts_parser_new();
        var context = new ParseContext(cancellationToken);
        var handle = GCHandle.Alloc(context);
        SyntaxTree? result = null;
        try
        {
            if (ts_parser_set_language(parser, grammar.Pointer) == 0)
            {
                return OperationResult<SyntaxTree>.Failure(ErrorCodes.Unsupported,
                    $"Grammar '{grammarId}' was built for a Tree-sitter ABI version this build does not support.");
            }

            var text = snapshot.GetText();
            nint tree;
            fixed (char* characters = text)
            {
                context.Text = (byte*)characters;
                context.ByteLength = (uint)text.Length * sizeof(char);
                var payload = (void*)GCHandle.ToIntPtr(handle);
                tree = ts_parser_parse_with_options(
                    parser,
                    oldTree: 0,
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

            result = new SyntaxTree(NewTree(tree, text), grammar);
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
