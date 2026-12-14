using Gerris.Core.Text;

namespace Gerris.Core.Documents;

/// <summary>
/// A lease on one immutable version of a document for background consumers (search, syntax, language servers,
/// agents). Later edits never change it. Dispose releases the reference so the old version's text can be reclaimed;
/// <see cref="Document.RetainedSnapshots"/> counts unreleased leases.
/// </summary>
public sealed class DocumentSnapshot : IDisposable
{
    private readonly Document _owner;
    private TextSnapshot? _text;

    internal DocumentSnapshot(Document owner, DocumentVersion version, TextSnapshot text, DocumentFormat format)
    {
        _owner = owner;
        _text = text;
        Version = version;
        Format = format;
    }

    public DocumentVersion Version { get; }

    public DocumentFormat Format { get; }

    public TextSnapshot Text => _text ?? throw new ObjectDisposedException(nameof(DocumentSnapshot), $"Snapshot of version {Version} was released.");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _text, null) is not null)
        {
            _owner.ReleaseSnapshot();
        }
    }
}
