using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Syntax;

namespace Gerris.Languages.Highlighting;

/// <summary>Highlight spans for a text range, in document offsets, sorted and non-overlapping.</summary>
/// <param name="Queried">The range the grammar query was run over. Spans never extend past the requested range.</param>
/// <param name="Spans">Non-overlapping spans in document offsets. Plain text has no span.</param>
/// <param name="CapturesExamined">Number of grammar captures the query returned for <paramref name="Queried"/>.</param>
public sealed record HighlightedText(TextRange Queried, IReadOnlyList<DocumentHighlightSpan> Spans, int CapturesExamined);

/// <summary>
/// Colours syntax trees with the Tree-sitter highlight queries bundled as embedded resources (G-106).
/// Each grammar's query is compiled once, on first use, and cached until this instance is disposed.
/// Disposing while a <see cref="Highlight"/> call is running is not allowed.
/// </summary>
public sealed class TreeSitterHighlighter(GrammarStore grammars) : IDisposable
{
    /// <summary>
    /// Upper bound on captures per query. Reaching it fails the highlight rather than returning partial spans. Measured
    /// densities: minified JavaScript about 860 captures per KiB, dense C# about 390 per KiB, so 128 KiB of captures
    /// covers a 64 KiB window with margin.
    /// </summary>
    public const int MaxCaptures = 128 * 1024;

    private readonly Dictionary<string, SyntaxQuery> _queries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>Whether a highlight query is bundled for <paramref name="grammarId"/>.</summary>
    public static bool HasQuery(string grammarId) =>
        typeof(TreeSitterHighlighter).Assembly.GetManifestResourceInfo(QueryResourceName(grammarId)) is not null;

    /// <summary>
    /// Highlights <paramref name="tree"/> within <paramref name="range"/> (the whole text when null).
    /// Fails with <c>InvalidArgument</c> when the range is outside the text, when no query is bundled for the
    /// grammar, or with <c>LimitExceeded</c> when the query hits its capture or match limit.
    /// </summary>
    public OperationResult<HighlightedText> Highlight(SyntaxTree tree, TextRange? range = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tree);
        var text = tree.Text;
        var target = range ?? TextRange.FromBounds(0, text.Length);
        if (!target.FitsIn(text.Length))
        {
            return OperationResult<HighlightedText>.Failure(ErrorCodes.InvalidArgument, "The highlight range is outside the text.");
        }

        var query = QueryFor(tree.GrammarId);
        if (!query.IsSuccess)
        {
            return OperationResult<HighlightedText>.Failure(query.Error!);
        }

        var result = query.Value.Execute(tree, target, MaxCaptures, MaxCaptures, ct);
        if (!result.IsSuccess)
        {
            return OperationResult<HighlightedText>.Failure(result.Error!);
        }

        if (result.Value.Truncated || result.Value.MatchLimitExceeded)
        {
            return OperationResult<HighlightedText>.Failure(ErrorCodes.LimitExceeded,
                "The highlight query exceeded its capture or match limit.");
        }

        var captures = result.Value.Captures;
        return OperationResult<HighlightedText>.Success(
            new HighlightedText(target, HighlightResolver.Resolve(captures, target), captures.Count));
    }

    /// <summary>Releases every compiled query. Call only when no highlight is running.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var query in _queries.Values)
            {
                query.Dispose();
            }

            _queries.Clear();
        }
    }

    private OperationResult<SyntaxQuery> QueryFor(string grammarId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_queries.TryGetValue(grammarId, out var cached))
            {
                return OperationResult<SyntaxQuery>.Success(cached);
            }

            var source = ReadQuery(grammarId);
            if (source is null)
            {
                return OperationResult<SyntaxQuery>.Failure(ErrorCodes.InvalidArgument,
                    $"No highlight query is bundled for grammar '{grammarId}'.",
                    new Dictionary<string, string> { ["reason"] = "query_unavailable", ["grammar"] = grammarId });
            }

            var compiled = SyntaxQuery.Compile(grammars, grammarId, source);
            if (!compiled.IsSuccess)
            {
                return compiled;
            }

            _queries[grammarId] = compiled.Value;
            return compiled;
        }
    }

    private static string QueryResourceName(string grammarId) => $"Gerris.Languages.Highlighting.Queries.{grammarId}.scm";

    private static string? ReadQuery(string grammarId)
    {
        using var stream = typeof(TreeSitterHighlighter).Assembly.GetManifestResourceStream(QueryResourceName(grammarId));
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
