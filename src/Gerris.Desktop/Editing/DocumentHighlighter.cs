using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The highlight spans of one open document, for the colorizer. Tree-sitter spans cover the visible range: the
/// document is parsed once per version and only the viewport is queried, on the thread pool. TextMate spans are
/// tokenized line by line from the top of the document, on demand from <see cref="SpansOf"/>, and kept until the
/// text changes. Plain text has no spans.
/// <para>
/// Updates are serialized: an update runs only after the previous one finished, so a pool query never reads a tree
/// that a newer update has disposed. An update superseded while it waited does no work.
/// </para>
/// UI thread only; <see cref="UpdateAsync"/> resumes on the UI thread.
/// </summary>
internal sealed class DocumentHighlighter(SyntaxParser parser, ViewportHighlighter viewport, FallbackHighlighter fallback) : IDisposable
{
    private static readonly IReadOnlyList<HighlightSpan> NoSpans = [];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, List<HighlightSpan>> _treeSpans = new();
    private readonly List<FallbackLineState?> _textMateStates = new();
    private readonly List<IReadOnlyList<HighlightSpan>> _textMateSpans = new();
    private LanguageDefinition? _language;
    private HighlightSelection? _selection;
    private TextSnapshot? _snapshot;
    private DocumentVersion? _version;
    private SyntaxTree? _tree;
    private long _request;
    private bool _disposed;

    /// <summary>Raised on the UI thread when new Tree-sitter spans are stored, so the view should repaint.</summary>
    public event Action? Changed;

    /// <summary>The engine of the current language; <see cref="HighlightEngine.Plain"/> before the first update.</summary>
    public HighlightEngine Engine => _selection?.Engine ?? HighlightEngine.Plain;

    /// <summary>
    /// Highlights <paramref name="snapshot"/> (the text at <paramref name="version"/>) for <paramref name="language"/>,
    /// painting only <paramref name="visible"/>. Selects the engine when the language changed, and reparses when the
    /// version did. Call again after every edit or scroll.
    /// </summary>
    /// <returns>The error of a failed parse or query; the spans then stay as they were.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<OperationResult<Unit>> UpdateAsync(LanguageDefinition? language, DocumentVersion version, TextSnapshot snapshot, TextRange visible, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var request = ++_request;
        await _gate.WaitAsync(ct);
        try
        {
            return await UpdateCoreAsync(request, language, version, snapshot, visible, ct);
        }
        finally
        {
            _gate.Release();
            if (_disposed)
            {
                DisposeTree();
            }
        }
    }

    /// <summary>The spans of a line (zero-based) of the snapshot last passed to <see cref="UpdateAsync"/>; empty when none are known.</summary>
    public IReadOnlyList<HighlightSpan> SpansOf(int line)
    {
        return _selection?.Engine switch
        {
            HighlightEngine.TreeSitter => _treeSpans.TryGetValue(line, out var spans) ? spans : NoSpans,
            HighlightEngine.TextMate => TextMateSpans(line),
            _ => NoSpans,
        };
    }

    public void Dispose()
    {
        _disposed = true;
        if (_gate.CurrentCount == 1)
        {
            DisposeTree();
        }

        _gate.Dispose();
    }

    private async Task<OperationResult<Unit>> UpdateCoreAsync(long request, LanguageDefinition? language, DocumentVersion version, TextSnapshot snapshot, TextRange visible, CancellationToken ct)
    {
        if (request != _request)
        {
            return OperationResult<Unit>.Success(Unit.Value);
        }

        if (language != _language)
        {
            var selection = language is null ? null : await Task.Run(() => fallback.Select(language), ct);
            if (request != _request)
            {
                return OperationResult<Unit>.Success(Unit.Value);
            }

            _language = language;
            _selection = selection;
            DisposeTree();
            ClearSpans();
        }

        _snapshot = snapshot;
        switch (_selection?.Engine)
        {
            case HighlightEngine.TextMate:
                if (_version != version)
                {
                    _version = version;
                    ClearSpans();
                }

                return OperationResult<Unit>.Success(Unit.Value);
            case HighlightEngine.TreeSitter:
                break;
            default:
                return OperationResult<Unit>.Success(Unit.Value);
        }

        if (_tree is null || _version != version)
        {
            var parsed = await parser.ParseAsync(_language!.Grammar!, snapshot, ct);
            if (request != _request)
            {
                if (parsed.IsSuccess)
                {
                    parsed.Value.Dispose();
                }

                return OperationResult<Unit>.Success(Unit.Value);
            }

            if (!parsed.IsSuccess)
            {
                return parsed.Error!;
            }

            DisposeTree();
            _tree = parsed.Value;
            _version = version;
        }

        var tree = _tree;
        var token = viewport.Begin();
        var highlighted = await Task.Run(() => viewport.Highlight(token, tree, version, visible, ct), ct);
        if (!highlighted.IsSuccess)
        {
            return highlighted.Error!;
        }

        _treeSpans.Clear();
        foreach (var (line, span) in DocumentHighlights.SplitByLine(snapshot.GetText(), highlighted.Value.Spans))
        {
            if (!_treeSpans.TryGetValue(line, out var spans))
            {
                _treeSpans[line] = spans = [];
            }

            spans.Add(span);
        }

        Changed?.Invoke();
        return OperationResult<Unit>.Success(Unit.Value);
    }

    private IReadOnlyList<HighlightSpan> TextMateSpans(int line)
    {
        // A line's state depends on every line above it, so the lines are tokenized in order up to the requested one.
        while (_textMateSpans.Count <= line)
        {
            var index = _textMateSpans.Count;
            if (_snapshot is null || index >= _snapshot.LineCount)
            {
                return NoSpans;
            }

            var (start, length, _) = _snapshot.GetLine(index);
            var input = index == 0 ? null : _textMateStates[index - 1];
            var spans = new List<HighlightSpan>();
            var next = fallback.TokenizeLine(_selection!, _snapshot.GetText(start, length).AsMemory(), input, spans, out var complete);
            if (!complete)
            {
                return NoSpans;
            }

            _textMateStates.Add(next);
            _textMateSpans.Add(spans);
        }

        return _textMateSpans[line];
    }

    private void ClearSpans()
    {
        _treeSpans.Clear();
        _textMateStates.Clear();
        _textMateSpans.Clear();
    }

    private void DisposeTree()
    {
        _tree?.Dispose();
        _tree = null;
        _version = null;
    }
}
