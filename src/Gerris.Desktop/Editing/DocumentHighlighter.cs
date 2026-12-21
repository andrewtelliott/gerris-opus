using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Providers;
using Gerris.Languages.Syntax;
using Gerris.Languages.Syntax.Injection;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The shared highlighting services an editor uses: the parser, the tree query and the TextMate tokenizer. Workspace
/// is read each time a language is selected; its trust decision decides whether a workspace's own grammar is used.
/// </summary>
internal sealed record EditorHighlighting(Func<Document, CancellationToken, Task<OperationResult<SyntaxLease>>> Lease, SyntaxParser Parser, TreeSitterHighlighter TreeSitter, FallbackHighlighter Fallback, Func<ProviderWorkspace?> Workspace);

/// <summary>
/// The highlight spans of one open document, for the colorizer. Tree-sitter spans cover the visible range: the
/// document's tree comes from its engine lease (one incremental parse per burst of edits), and only
/// the viewport is queried, on the thread pool. In HTML and Razor documents the embedded regions (script, style, C#)
/// are parsed with their own grammars and replace the host's spans inside them. TextMate spans are tokenized line by
/// line on the thread pool, in chunks that are published as they finish; a change invalidates the lines from its
/// first edited line on. Plain text has no spans.
/// <para>
/// Until new spans arrive the previous ones are kept, so a finished edit does not flash to plain text (a language
/// change does clear TextMate spans, whose line states belong to the old language). A result for a version older than
/// the newest, or for a language replaced while it ran, is discarded.
/// </para>
/// UI thread only; <see cref="UpdateAsync"/> starts synchronously and resumes on the UI thread.
/// </summary>
internal sealed class DocumentHighlighter : IDisposable
{
    /// <summary>TextMate lines tokenized per pool job, so progress can be published between jobs.</summary>
    private const int TextMateChunkLines = 400;

    private static readonly IReadOnlyList<HighlightSpan> NoSpans = [];

    private readonly SyntaxParser _parser;
    private readonly TreeSitterHighlighter _treeSitter;
    private readonly ViewportHighlighter _viewport;
    private readonly FallbackHighlighter _fallback;
    private readonly Func<CancellationToken, Task<OperationResult<SyntaxLease>>> _lease;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<FallbackLineState?> _textMateStates = [];
    private readonly List<List<HighlightSpan>> _textMateSpans = [];
    private Dictionary<int, List<HighlightSpan>> _treeSpans = new();
    private HighlightSelection? _selection;
    private string? _grammar;
    private DocumentVersion _latest;
    private DocumentVersion? _textMateVersion;
    private int _textMateGeneration;
    private int _generation;
    private bool _disposed;

    /// <param name="lease">Leases the document's syntax tree for its current language from the engine. Not disposed by this class.</param>
    /// <param name="parser">Parses the embedded regions. Not disposed by this class.</param>
    /// <param name="treeSitter">Queries the trees. Not disposed by this class.</param>
    /// <param name="fallback">Selects and tokenizes TextMate lines. Not disposed by this class.</param>
    public DocumentHighlighter(Func<CancellationToken, Task<OperationResult<SyntaxLease>>> lease, SyntaxParser parser, TreeSitterHighlighter treeSitter, FallbackHighlighter fallback)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(parser);
        ArgumentNullException.ThrowIfNull(treeSitter);
        ArgumentNullException.ThrowIfNull(fallback);
        _lease = lease;
        _parser = parser;
        _treeSitter = treeSitter;
        _viewport = new ViewportHighlighter(treeSitter);
        _fallback = fallback;
    }

    /// <summary>Raised on the UI thread when spans were stored, so the view should repaint.</summary>
    public event Action? Changed;

    /// <summary>The engine of the current language; <see cref="HighlightEngine.Plain"/> before one is set.</summary>
    public HighlightEngine Engine => _selection?.Engine ?? HighlightEngine.Plain;

    /// <summary>
    /// Sets the language. The selection is computed on the thread pool; a language set while it runs replaces it, and
    /// the superseded result is dropped. A new language discards the results still running and the TextMate spans.
    /// <paramref name="workspace"/> is the trust decision for a grammar the language's workspace ships; null means untrusted.
    /// </summary>
    public async Task SetLanguageAsync(LanguageDefinition? language, ProviderWorkspace? workspace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var generation = ++_generation;
        var selection = language is null ? null : await Task.Run(() => _fallback.Select(language, workspace));
        if (_disposed || generation != _generation)
        {
            return;
        }

        _selection = selection;
        _grammar = selection?.Engine == HighlightEngine.TreeSitter ? language?.Grammar : null;
        ResetTextMate();
    }

    /// <summary>
    /// Highlights the visible range of <paramref name="snapshot"/>, the text at <paramref name="version"/>.
    /// <paramref name="change"/> is the change that produced <paramref name="version"/>; pass every change in order so
    /// the Tree-sitter session can reparse incrementally and TextMate keeps its unchanged lines. Pass null for a view
    /// change at the same version (scrolling): nothing is reparsed or retokenized.
    /// </summary>
    /// <returns>The error of a failed query, or success; a superseded update succeeds without publishing.</returns>
    public async Task<OperationResult<Unit>> UpdateAsync(DocumentVersion version, TextSnapshot snapshot, DocumentChange? change, TextRange visible, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (version < _latest)
        {
            return OperationResult<Unit>.Success(Unit.Value);
        }

        _latest = version;
        var generation = _generation;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        return _selection?.Engine switch
        {
            HighlightEngine.TreeSitter => await UpdateTreeAsync(version, snapshot, visible, generation, linked.Token),
            HighlightEngine.TextMate => await UpdateTextMateAsync(version, snapshot, change, visible, generation, linked.Token),
            _ => OperationResult<Unit>.Success(Unit.Value),
        };
    }

    /// <summary>The spans of a line (zero-based) as last published; empty when none are known yet.</summary>
    public IReadOnlyList<HighlightSpan> SpansOf(int line) => Engine switch
    {
        HighlightEngine.TreeSitter => _treeSpans.TryGetValue(line, out var spans) ? spans : NoSpans,
        HighlightEngine.TextMate => (uint)line < (uint)_textMateSpans.Count ? _textMateSpans[line] : NoSpans,
        _ => NoSpans,
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _treeSpans = new();
        ResetTextMate();
    }

    private async Task<OperationResult<Unit>> UpdateTreeAsync(DocumentVersion version, TextSnapshot snapshot, TextRange visible, int generation, CancellationToken ct)
    {
        var lease = await _lease(ct);
        if (!lease.IsSuccess)
        {
            // A document over the syntax size limit stays plain; that is not an error to show.
            if (lease.Error!.Code == ErrorCodes.LimitExceeded)
            {
                _treeSpans = new();
                Changed?.Invoke();
                return OperationResult<Unit>.Success(Unit.Value);
            }

            return lease.Error!;
        }

        using var leased = lease.Value;
        if (_disposed || generation != _generation || version != _latest || leased.Version != version)
        {
            return OperationResult<Unit>.Success(Unit.Value);
        }

        var tree = leased.Tree;
        var token = _viewport.Begin();
        var host = await Task.Run(() => _viewport.Highlight(token, tree, version, visible, ct), ct);
        if (!host.IsSuccess)
        {
            return host.Error!;
        }

        (List<EmbeddedRegion> Regions, List<DocumentHighlightSpan> Spans)? embedded = _grammar is "html" or "razor"
            ? await EmbeddedAsync(tree, snapshot, visible, ct)
            : null;
        var merged = embedded is null
            ? host.Value.Spans
            : Merge(host.Value.Spans, embedded.Value.Regions, embedded.Value.Spans);
        var lines = await Task.Run(() => ToLines(snapshot.GetText(), merged), ct);
        if (_disposed || generation != _generation || version != _latest)
        {
            return OperationResult<Unit>.Success(Unit.Value);
        }

        _treeSpans = lines;
        Changed?.Invoke();
        return OperationResult<Unit>.Success(Unit.Value);
    }

    /// <summary>
    /// Highlights the embedded regions that overlap the visible range. Each region is a contiguous host range, so its
    /// spans map back by adding the region's start. A region whose grammar fails stays plain.
    /// </summary>
    private async Task<(List<EmbeddedRegion> Regions, List<DocumentHighlightSpan> Spans)> EmbeddedAsync(SyntaxTree tree, TextSnapshot snapshot, TextRange visible, CancellationToken ct)
    {
        var regions = await Task.Run(() => EmbeddedRegionFinder.Find(tree).ToList(), ct);
        var spans = new List<DocumentHighlightSpan>();
        foreach (var region in regions)
        {
            if (region.Range.End <= visible.Start || region.Range.Start >= visible.End)
            {
                continue;
            }

            var parsed = await _parser.ParseAsync(region.Grammar, TextBuffer.FromText(snapshot.GetText(region.Range)).Snapshot, ct);
            if (!parsed.IsSuccess)
            {
                continue;
            }

            using var regionTree = parsed.Value;
            var from = Math.Max(region.Range.Start, visible.Start);
            var to = Math.Min(region.Range.End, visible.End);
            for (var start = from; start < to; start += ViewportHighlighter.MaxWindowChars)
            {
                var local = TextRange.FromBounds(start - region.Range.Start, Math.Min(start + ViewportHighlighter.MaxWindowChars, to) - region.Range.Start);
                var highlighted = await Task.Run(() => _treeSitter.Highlight(regionTree, local, ct), ct);
                if (!highlighted.IsSuccess)
                {
                    break;
                }

                foreach (var span in highlighted.Value.Spans)
                {
                    spans.Add(span with { Start = span.Start + region.Range.Start });
                }
            }
        }

        return (regions, spans);
    }

    /// <summary>Clips host spans out of the regions and adds the regions' own spans, sorted by start. Regions are sorted and disjoint.</summary>
    private static List<DocumentHighlightSpan> Merge(IReadOnlyList<DocumentHighlightSpan> host, IReadOnlyList<EmbeddedRegion> regions, List<DocumentHighlightSpan> embedded)
    {
        var result = new List<DocumentHighlightSpan>(host.Count + embedded.Count);
        var first = 0;
        foreach (var span in host)
        {
            var end = span.Start + span.Length;
            while (first < regions.Count && regions[first].Range.End <= span.Start)
            {
                first++;
            }

            var cursor = span.Start;
            for (var i = first; i < regions.Count && regions[i].Range.Start < end; i++)
            {
                if (regions[i].Range.Start > cursor)
                {
                    result.Add(new DocumentHighlightSpan(cursor, regions[i].Range.Start - cursor, span.Category));
                }

                cursor = Math.Max(cursor, regions[i].Range.End);
            }

            if (cursor < end)
            {
                result.Add(new DocumentHighlightSpan(cursor, end - cursor, span.Category));
            }
        }

        result.AddRange(embedded);
        result.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return result;
    }

    private static Dictionary<int, List<HighlightSpan>> ToLines(string text, IReadOnlyList<DocumentHighlightSpan> spans)
    {
        var lines = new Dictionary<int, List<HighlightSpan>>();
        foreach (var (line, span) in DocumentHighlights.SplitByLine(text, spans))
        {
            if (!lines.TryGetValue(line, out var list))
            {
                lines[line] = list = [];
            }

            list.Add(span);
        }

        return lines;
    }

    private async Task<OperationResult<Unit>> UpdateTextMateAsync(DocumentVersion version, TextSnapshot snapshot, DocumentChange? change, TextRange visible, int generation, CancellationToken ct)
    {
        var selection = _selection!;
        if (version != _textMateVersion)
        {
            // Lines above the first edited line are unchanged; a change not built on the cached version drops all.
            if (change is { Edits.Count: > 0 } && change.OldVersion == _textMateVersion)
            {
                var firstEdit = change.Edits.Min(edit => edit.Range.Start);
                var dirty = snapshot.GetLineIndex(firstEdit);
                if (dirty < _textMateSpans.Count)
                {
                    _textMateSpans.RemoveRange(dirty, _textMateSpans.Count - dirty);
                    _textMateStates.RemoveRange(dirty, _textMateStates.Count - dirty);
                }

                _textMateGeneration++;
            }
            else
            {
                ResetTextMate();
            }

            _textMateVersion = version;
        }

        var target = Math.Min(snapshot.LineCount, snapshot.GetLineIndex(visible.End) + 1 + ViewportHighlighter.MarginLines);
        var tokenGeneration = _textMateGeneration;
        while (_textMateSpans.Count < target)
        {
            var from = _textMateSpans.Count;
            var to = Math.Min(target, from + TextMateChunkLines);
            var input = from == 0 ? null : _textMateStates[from - 1];
            var chunk = await Task.Run(() => TokenizeChunk(_fallback, selection, snapshot, input, from, to), ct);
            if (_disposed || generation != _generation || version != _latest || tokenGeneration != _textMateGeneration)
            {
                break;
            }

            _textMateStates.AddRange(chunk.States);
            _textMateSpans.AddRange(chunk.Spans);
            Changed?.Invoke();
            if (!chunk.Complete)
            {
                break;
            }
        }

        return OperationResult<Unit>.Success(Unit.Value);
    }

    /// <summary>Tokenizes lines <c>[from, to)</c>. Stops at the first line the tokenizer could not finish within its time limit.</summary>
    private static TextMateChunk TokenizeChunk(FallbackHighlighter fallback, HighlightSelection selection, TextSnapshot snapshot, FallbackLineState? input, int from, int to)
    {
        var states = new List<FallbackLineState?>();
        var spans = new List<List<HighlightSpan>>();
        var state = input;
        for (var line = from; line < to; line++)
        {
            var (start, length, _) = snapshot.GetLine(line);
            var lineSpans = new List<HighlightSpan>();
            var next = fallback.TokenizeLine(selection, snapshot.GetText(start, length).AsMemory(), state, lineSpans, out var complete);
            if (!complete)
            {
                return new TextMateChunk(states, spans, false);
            }

            states.Add(next);
            spans.Add(lineSpans);
            state = next;
        }

        return new TextMateChunk(states, spans, true);
    }

    private void ResetTextMate()
    {
        _textMateStates.Clear();
        _textMateSpans.Clear();
        _textMateVersion = null;
        _textMateGeneration++;
    }

    private readonly record struct TextMateChunk(List<FallbackLineState?> States, List<List<HighlightSpan>> Spans, bool Complete);
}
