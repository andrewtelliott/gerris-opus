using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp;

/// <summary>
/// The diagnostics one language server has published, by document (G-124). A publish replaces the document's previous
/// set. Exact duplicates within one set are dropped. A publish stamped with a version older than the document's current
/// version is stale and discarded. Closing a document clears its set. Thread-safe.
/// </summary>
internal sealed class LspDiagnosticsStore
{
    private static readonly IReadOnlyList<LspDiagnostic> None = [];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, IReadOnlyList<LspDiagnostic>> _byUri = new(StringComparer.Ordinal);

    /// <summary>
    /// Raised after a document's set is stored, or after a close forgets a set that existed. It runs on the calling thread
    /// (the reader, for a publish) and outside the lock.
    /// </summary>
    public event Action<LspDocumentUri>? Changed;

    /// <summary>
    /// Stores a publish, replacing the document's previous set. Returns false, storing nothing, when the publish carries a
    /// version older than <paramref name="currentVersion"/>. A null <paramref name="currentVersion"/> (document not open)
    /// accepts any publish.
    /// </summary>
    public bool Publish(PublishDiagnosticsResult result, long? currentVersion)
    {
        if (result.Version is { } version && currentVersion is { } current && version < current)
        {
            return false;
        }

        var set = result.Diagnostics.Distinct(DiagnosticComparer.Instance).ToArray();
        lock (_gate)
        {
            _byUri[result.Uri.Uri.AbsoluteUri] = set;
        }

        Changed?.Invoke(result.Uri);
        return true;
    }

    /// <summary>The document's current diagnostics; empty when none were published or the document was closed.</summary>
    public IReadOnlyList<LspDiagnostic> For(LspDocumentUri uri)
    {
        lock (_gate)
        {
            return _byUri.TryGetValue(uri.Uri.AbsoluteUri, out var set) ? set : None;
        }
    }

    /// <summary>Forgets the document's diagnostics, as <c>didClose</c> requires.</summary>
    public void Clear(LspDocumentUri uri)
    {
        bool removed;
        lock (_gate)
        {
            removed = _byUri.Remove(uri.Uri.AbsoluteUri);
        }

        if (removed)
        {
            Changed?.Invoke(uri);
        }
    }

    private sealed class DiagnosticComparer : IEqualityComparer<LspDiagnostic>
    {
        public static readonly DiagnosticComparer Instance = new();

        public bool Equals(LspDiagnostic? left, LspDiagnostic? right) =>
            left is not null && right is not null &&
            left.Range.Equals(right.Range) &&
            left.Severity == right.Severity &&
            left.Code == right.Code &&
            left.Source == right.Source &&
            left.Message == right.Message &&
            left.RelatedInformation.SequenceEqual(right.RelatedInformation);

        public int GetHashCode(LspDiagnostic diagnostic) =>
            HashCode.Combine(diagnostic.Range, diagnostic.Severity, diagnostic.Code, diagnostic.Source, diagnostic.Message);
    }
}
