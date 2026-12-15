using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Gerris.Core.Results;
using Gerris.Core.Text;
using TreeSitter;
using static Gerris.Languages.Syntax.TreeSitterQueryNative;

namespace Gerris.Languages.Syntax;

/// <summary>One node captured by a query match.</summary>
/// <param name="Name">The capture name, without the <c>@</c>.</param>
/// <param name="NodeType">The captured node's type, e.g. <c>identifier</c>.</param>
/// <param name="Range">The node's extent in UTF-16 code units, the same offsets as the parsed snapshot.</param>
/// <param name="PatternIndex">Zero-based index of the matching pattern in the query text.</param>
/// <param name="MatchIndex">
/// Zero-based ordinal of the match within one execution; captures of the same match share it and are adjacent.
/// </param>
public readonly record struct SyntaxCapture(string Name, string NodeType, TextRange Range, int PatternIndex, int MatchIndex);

/// <summary>What one execution of a <see cref="SyntaxQuery"/> found.</summary>
/// <param name="Captures">The captures, match by match in the order Tree-sitter reports the matches.</param>
/// <param name="Truncated">The capture limit stopped the execution; more matches exist.</param>
/// <param name="MatchLimitExceeded">
/// Tree-sitter had more matches in progress at once than the match limit allows and dropped the earliest of them,
/// so matches may be missing anywhere in the result.
/// </param>
public sealed record SyntaxQueryResult(IReadOnlyList<SyntaxCapture> Captures, bool Truncated, bool MatchLimitExceeded);

/// <summary>
/// A compiled Tree-sitter query for one grammar. It owns the native query and a lease on its grammar; disposing it
/// deletes the query and lets the grammar unload when nothing else uses it. One query can be executed any number of
/// times, also concurrently on different trees; it must not be disposed while an execution is running.
/// The text predicates of the binding apply (<c>#eq?</c>, <c>#match?</c>, <c>#any-of?</c> and their negations).
/// </summary>
public sealed class SyntaxQuery : IDisposable
{
    public const int DefaultMaxCaptures = 10_000;

    /// <summary>Default for Tree-sitter's limit on matches in progress at once.</summary>
    public const int DefaultMatchLimit = 256;

    /// <summary><c>details.reason</c> when a query is executed on a tree of another grammar.</summary>
    public const string GrammarMismatch = "grammar_mismatch";

    /// <summary><c>details.reason</c> when the requested range does not lie inside the tree's text.</summary>
    public const string RangeOutsideText = "range_outside_text";

    private readonly GrammarLease _grammar;

    /// <summary>Node type names by symbol id, so captures share one string per type instead of marshalling it each time.</summary>
    private readonly ConcurrentDictionary<ushort, string> _nodeTypes = new();

    private Query? _query;

    private SyntaxQuery(Query query, GrammarLease grammar)
    {
        _query = query;
        _grammar = grammar;
    }

    public string GrammarId => _grammar.GrammarId;

    public bool IsDisposed => _query is null;

    /// <summary>
    /// Compiles <paramref name="text"/> for a grammar (for a tree: its <see cref="SyntaxTree.GrammarId"/>). Never
    /// throws for query text: an invalid query is <see cref="ErrorCodes.InvalidArgument"/> with
    /// <c>details.kind</c> (<c>syntax</c>, <c>node_type</c>, <c>field</c>, <c>capture</c>, <c>structure</c> or
    /// <c>predicate</c>), <c>details.offset</c> (UTF-16 offset into <paramref name="text"/>; absent for
    /// <c>predicate</c>) and <c>details.grammar</c>. Node types of another grammar are <c>node_type</c> errors.
    /// An unavailable grammar is the <see cref="GrammarStore.Acquire"/> error. The caller disposes the query.
    /// </summary>
    public static OperationResult<SyntaxQuery> Compile(GrammarStore grammars, string grammarId, string text)
    {
        ArgumentNullException.ThrowIfNull(grammars);
        ArgumentNullException.ThrowIfNull(text);

        var acquired = grammars.Acquire(grammarId);
        if (!acquired.IsSuccess)
        {
            return OperationResult<SyntaxQuery>.Failure(acquired.Error);
        }

        var grammar = acquired.Value;
        SyntaxQuery? compiled = null;
        try
        {
            // The binding refuses blank text with an exception; Tree-sitter itself would accept it as zero patterns.
            if (string.IsNullOrWhiteSpace(text))
            {
                return Invalid(grammarId, "syntax", 0, "The query is empty.");
            }

            compiled = new SyntaxQuery(new Query(grammar.Language, text), grammar);
            return OperationResult.Success(compiled);
        }
        catch (Exception rejected) when (rejected is InvalidOperationException or ArgumentException)
        {
            return Diagnose(grammar, text, rejected);
        }
        finally
        {
            if (compiled is null)
            {
                grammar.Dispose();
            }
        }
    }

    /// <summary>
    /// Runs the query over <paramref name="tree"/> on the calling thread (call it from background work, not the UI
    /// thread) and returns the captures as values that do not reference the tree. The native cursor is deleted before
    /// this returns. The tree must not be edited or disposed meanwhile.
    /// </summary>
    /// <param name="tree">A tree of this query's grammar; another grammar is <see cref="ErrorCodes.InvalidArgument"/>.</param>
    /// <param name="range">
    /// Restricts the execution to matches that intersect this range (Tree-sitter semantics: such a match is returned
    /// whole, so some of its captures can lie outside the range). An empty range matches nothing. A range that is not
    /// inside the tree's text is <see cref="ErrorCodes.InvalidArgument"/>. <see langword="null"/> is the whole tree.
    /// </param>
    /// <param name="maxCaptures">
    /// Most captures returned. Matches are never split: the execution stops before the first match that does not
    /// fit, and the result is <see cref="SyntaxQueryResult.Truncated"/>.
    /// </param>
    /// <param name="matchLimit">
    /// Most matches Tree-sitter keeps in progress at once (<c>ts_query_cursor_set_match_limit</c>); bounds the memory
    /// and time of patterns with many partial matches. Exceeding it sets <see cref="SyntaxQueryResult.MatchLimitExceeded"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Checked before the execution and after every match; a cancelled execution is <see cref="ErrorCodes.Cancelled"/>.
    /// </param>
    /// <exception cref="ObjectDisposedException">The query or the tree was disposed.</exception>
    public OperationResult<SyntaxQueryResult> Execute(
        SyntaxTree tree,
        TextRange? range = null,
        int maxCaptures = DefaultMaxCaptures,
        int matchLimit = DefaultMatchLimit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCaptures);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(matchLimit);
        var query = _query ?? throw new ObjectDisposedException(nameof(SyntaxQuery));
        var parsed = tree.Tree;

        if (cancellationToken.IsCancellationRequested)
        {
            return Cancelled();
        }

        if (!string.Equals(tree.GrammarId, GrammarId, StringComparison.Ordinal))
        {
            return OperationResult<SyntaxQueryResult>.Failure(ErrorCodes.InvalidArgument,
                $"The query was compiled for grammar '{GrammarId}' and cannot run on a '{tree.GrammarId}' tree.",
                new Dictionary<string, string> { ["reason"] = GrammarMismatch, ["grammar"] = GrammarId });
        }

        var length = parsed.Source.Length;
        if (range is { } requested && !requested.FitsIn(length))
        {
            return OperationResult<SyntaxQueryResult>.Failure(ErrorCodes.InvalidArgument,
                $"The range {requested} is outside the text ({length:N0} characters).",
                new Dictionary<string, string>
                {
                    ["reason"] = RangeOutsideText,
                    ["length"] = length.ToString(CultureInfo.InvariantCulture),
                });
        }

        var captures = new List<SyntaxCapture>();

        // Tree-sitter reads an end offset of 0 as "no end", so an empty range at offset 0 would query the whole tree.
        if (range is { IsEmpty: true })
        {
            return OperationResult.Success(new SyntaxQueryResult(captures, Truncated: false, MatchLimitExceeded: false));
        }

        using var cursor = new QueryCursor { MatchLimit = (uint)matchLimit };
        if (range is { } bounded)
        {
            cursor.SetRange(bounded.Start, bounded.End);
        }

        cursor.Execute(query, parsed.RootNode);

        var truncated = false;
        var matchIndex = 0;
        foreach (var match in cursor.Matches)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }

            var matched = match.Captures;
            if (matched.Count > maxCaptures - captures.Count)
            {
                truncated = true;
                break;
            }

            for (var i = 0; i < matched.Count; i++)
            {
                var node = matched[i].Node;
                captures.Add(new SyntaxCapture(
                    matched[i].Name,
                    NodeType(node),
                    TextRange.FromBounds(node.StartIndex, node.EndIndex),
                    match.PatternIndex,
                    matchIndex));
            }

            matchIndex++;
        }

        return OperationResult.Success(new SyntaxQueryResult(captures, truncated, cursor.IsMatchLimitExceeded));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _query, null) is { } query)
        {
            query.Dispose();
            _grammar.Dispose();
        }
    }

    private string NodeType(Node node)
    {
        var symbol = node.TypeId;
        return _nodeTypes.TryGetValue(symbol, out var type) ? type : _nodeTypes.GetOrAdd(symbol, node.Type);
    }

    private static OperationResult<SyntaxQueryResult> Cancelled() =>
        OperationResult<SyntaxQueryResult>.Failure(ErrorCodes.Cancelled, "The query was cancelled.");

    /// <summary>
    /// Explains why the binding refused <paramref name="text"/> by compiling it with Tree-sitter directly: either
    /// Tree-sitter reports where and what the error is, or it accepts the query and the binding rejected a predicate.
    /// </summary>
    private static unsafe OperationResult<SyntaxQuery> Diagnose(GrammarLease grammar, string text, Exception rejected)
    {
        var source = Encoding.UTF8.GetBytes(text);
        uint errorOffset = 0;
        var errorType = ErrorNone;
        nint query;
        fixed (byte* bytes = source)
        {
            query = ts_query_new(grammar.Pointer, bytes, (uint)source.Length, &errorOffset, &errorType);
        }

        var grammarId = grammar.GrammarId;
        if (query != 0)
        {
            ts_query_delete(query);
            return Invalid(grammarId, "predicate", offset: null, $"The query has an invalid predicate: {rejected.Message}");
        }

        if (errorType == ErrorLanguage)
        {
            return OperationResult<SyntaxQuery>.Failure(ErrorCodes.Unsupported,
                $"Grammar '{grammarId}' was built for a Tree-sitter ABI version this build does not support.");
        }

        var offset = Encoding.UTF8.GetCharCount(source, 0, (int)Math.Min(errorOffset, (uint)source.Length));
        var name = NameAt(text, offset);
        var (kind, problem) = errorType switch
        {
            ErrorNodeType => ("node_type", $"unknown node type '{name}'"),
            ErrorField => ("field", $"unknown field '{name}'"),
            ErrorCapture => ("capture", $"unknown capture '@{name}'"),
            ErrorStructure => ("structure", "this pattern can never match"),
            _ => ("syntax", "syntax error"),
        };
        return Invalid(grammarId, kind, offset, $"The query is invalid for grammar '{grammarId}' at offset {offset}: {problem}.");
    }

    /// <summary>The node type, field or capture name that starts at <paramref name="offset"/> (may be empty).</summary>
    private static string NameAt(string text, int offset)
    {
        var end = offset;
        while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '_' or '-' or '.' or '?' or '!'))
        {
            end++;
        }

        return text[offset..end];
    }

    private static OperationResult<SyntaxQuery> Invalid(string grammarId, string kind, int? offset, string message)
    {
        var details = new Dictionary<string, string> { ["kind"] = kind, ["grammar"] = grammarId };
        if (offset is { } at)
        {
            details["offset"] = at.ToString(CultureInfo.InvariantCulture);
        }

        return OperationResult<SyntaxQuery>.Failure(ErrorCodes.InvalidArgument, message, details);
    }
}
