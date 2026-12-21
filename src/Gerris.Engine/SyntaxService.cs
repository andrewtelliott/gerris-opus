using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;

namespace Gerris.Engine;

/// <summary>
/// The engine's syntax trees: one <see cref="SyntaxSession"/> per open document, shared by the UI and MCP. A session
/// is created on the first lease, records every change as it is made (without parsing), and is released with
/// <see cref="Release"/> when the document closes. Several edits between two leases are therefore one incremental parse. The
/// grammar store, parser and highlighter are shared by every session and disposed with the service.
/// </summary>
public sealed class SyntaxService : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Document, Entry> _entries = new(ReferenceEqualityComparer.Instance);
    private readonly LanguageRegistry _languages;
    private readonly Func<Document, string?> _pathOf;
    private readonly SyntaxParser _parser;
    private bool _disposed;

    /// <param name="languages">Detects each document's grammar from its path.</param>
    /// <param name="pathOf">The workspace path of an open document, or null when the document is not open.</param>
    internal SyntaxService(LanguageRegistry languages, Func<Document, string?> pathOf)
    {
        _languages = languages;
        _pathOf = pathOf;
        Grammars = new GrammarStore();
        _parser = new SyntaxParser(Grammars);
        Highlighter = new TreeSitterHighlighter(Grammars);
    }

    /// <summary>Compiled grammars and their availability; shared with every host, never created by a consumer.</summary>
    public GrammarStore Grammars { get; }

    /// <summary>Tokenizes a tree with the grammar's highlight queries; shares <see cref="Grammars"/>.</summary>
    public TreeSitterHighlighter Highlighter { get; }

    /// <summary>
    /// Leases the syntax tree of the document's current version. The engine keeps one session per open document,
    /// so every caller sees the same tree.
    /// </summary>
    /// <returns>
    /// <c>not_found</c> when the document is not open in the workspace, <c>unsupported</c> when its language has no
    /// grammar, <c>invalid_state</c> after disposal, or the parse's own failure.
    /// </returns>
    public Task<OperationResult<SyntaxLease>> LeaseAsync(Document document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var (version, snapshot) = document.Current;
        var acquired = Acquire(document);
        if (!acquired.IsSuccess)
        {
            return Task.FromResult(OperationResult<SyntaxLease>.Failure(acquired.Error));
        }

        return acquired.Value.Session.RequestAsync(version, snapshot, cancellationToken);
    }

    /// <summary>Releases the session of a closed document; a later lease of the same document starts a new one.</summary>
    public void Release(Document document)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.Remove(document, out entry))
            {
                return;
            }
        }

        document.Changed -= entry.Handler;
        entry.Session.Dispose();
    }

    /// <summary>Releases every session, then the shared grammar store, highlighter and parser.</summary>
    public void Dispose()
    {
        List<KeyValuePair<Document, Entry>> entries;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            entries = [.. _entries];
            _entries.Clear();
        }

        foreach (var (document, entry) in entries)
        {
            document.Changed -= entry.Handler;
            entry.Session.Dispose();
        }

        Highlighter.Dispose();
    }

    private OperationResult<Entry> Acquire(Document document)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return OperationResult<Entry>.Failure(ErrorCodes.InvalidState, "The syntax service is disposed.");
            }

            if (_entries.TryGetValue(document, out var known))
            {
                return OperationResult.Success(known);
            }
        }

        var path = _pathOf(document);
        if (path is null)
        {
            return OperationResult<Entry>.Failure(ErrorCodes.NotFound, "The document is not open in the workspace.");
        }

        var grammar = _languages.Detect(path).Grammar;
        if (grammar is null)
        {
            return OperationResult<Entry>.Failure(ErrorCodes.Unsupported, $"'{path}' has no syntax grammar.",
                new Dictionary<string, string> { ["reason"] = "no_grammar" });
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return OperationResult<Entry>.Failure(ErrorCodes.InvalidState, "The syntax service is disposed.");
            }

            if (_entries.TryGetValue(document, out var raced))
            {
                return OperationResult.Success(raced);
            }

            var entry = new Entry(new SyntaxSession(_parser, grammar));
            entry.Handler = change => entry.Session.Record(change, document.Current.Snapshot);
            document.Changed += entry.Handler;
            _entries.Add(document, entry);
            return OperationResult.Success(entry);
        }
    }

    /// <summary>One document's session and the handler that records its changes into the session.</summary>
    private sealed class Entry(SyntaxSession session)
    {
        public SyntaxSession Session { get; } = session;

        public Action<DocumentChange> Handler { get; set; } = _ => { };
    }
}
