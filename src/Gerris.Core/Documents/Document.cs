using Gerris.Core.Text;

namespace Gerris.Core.Documents;

/// <summary>
/// An open document: the authoritative text buffer, its version and its on-disk format.
/// Mutations advance <see cref="Version"/>; later tasks route them through versioned edit batches (G-038).
/// </summary>
public sealed class Document
{
    public Document(TextBuffer buffer, DocumentFormat format)
    {
        Buffer = buffer;
        Format = format;
    }

    public TextBuffer Buffer { get; }

    public DocumentFormat Format { get; set; }

    public DocumentVersion Version { get; private set; } = DocumentVersion.Initial;

    public TextSnapshot Snapshot => Buffer.Snapshot;

    /// <summary>Inserts the document's configured line terminator (never a hard-coded "\n").</summary>
    public void InsertNewline(int offset)
    {
        Buffer.Insert(offset, Format.NewlineText);
        Version = Version.Next();
    }
}
