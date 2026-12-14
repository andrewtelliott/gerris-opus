using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Documents;

/// <summary>
/// An open document: the authoritative text buffer, its version and its on-disk format.
/// All mutations go through <see cref="ApplyEdits"/>: a batch is validated against the expected version and
/// applied atomically as exactly one new version, or rejected without any change.
/// </summary>
public sealed class Document
{
    private readonly TextBuffer _buffer;
    private readonly Lock _gate = new();
    private DocumentVersion _version = DocumentVersion.Initial;

    public Document(TextBuffer buffer, DocumentFormat format)
    {
        _buffer = buffer;
        Format = format;
    }

    /// <summary>
    /// Raised after each committed change, on the committing thread and in commit order (handlers run while the
    /// document's write lock is held, so they must be quick: enqueue work, don't do it).
    /// </summary>
    public event Action<DocumentChange>? Changed;

    public DocumentFormat Format { get; set; }

    public DocumentVersion Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    public TextSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _buffer.Snapshot;
            }
        }
    }

    /// <summary>Current version and its text, read consistently.</summary>
    public (DocumentVersion Version, TextSnapshot Snapshot) Current
    {
        get
        {
            lock (_gate)
            {
                return (_version, _buffer.Snapshot);
            }
        }
    }

    /// <summary>
    /// Applies <paramref name="edits"/> (ranges in <paramref name="expectedVersion"/> coordinates) as one version.
    /// Fails with <c>stale_version</c> when the document moved on, or <c>invalid_argument</c> when a range lies
    /// outside the text, two ranges overlap, or two insertions share a position (their order would be ambiguous).
    /// </summary>
    public OperationResult<DocumentChange> ApplyEdits(DocumentVersion expectedVersion, IReadOnlyList<TextEdit> edits) =>
        Commit(expectedVersion, edits, ChangeReason.Edit);

    /// <summary>Inserts the document's configured line terminator (never a hard-coded "\n").</summary>
    public OperationResult<DocumentChange> InsertNewline(int offset)
    {
        var version = Version;
        return ApplyEdits(version, [TextEdit.Insert(offset, Format.NewlineText)]);
    }

    internal OperationResult<DocumentChange> Commit(DocumentVersion expectedVersion, IReadOnlyList<TextEdit> edits, ChangeReason reason)
    {
        ArgumentNullException.ThrowIfNull(edits);
        lock (_gate)
        {
            if (expectedVersion != _version)
            {
                return OperationResult<DocumentChange>.Failure(ErrorCodes.StaleVersion,
                    $"Edits were made against version {expectedVersion} but the document is at version {_version}.",
                    new Dictionary<string, string> { ["expected"] = expectedVersion.ToString(), ["actual"] = _version.ToString() });
            }

            var sorted = edits.OrderBy(e => e.Range.Start).ThenBy(e => e.Range.End).ToList();
            var validation = Validate(sorted, _buffer.Length);
            if (validation is not null)
            {
                return OperationResult<DocumentChange>.Failure(ErrorCodes.InvalidArgument, validation);
            }

            if (sorted.Count == 0)
            {
                return OperationResult.Success(new DocumentChange(_version, _version, [], reason));
            }

            for (var i = sorted.Count - 1; i >= 0; i--)
            {
                _buffer.Replace(sorted[i].Range.Start, sorted[i].Range.Length, sorted[i].NewText);
            }

            var oldVersion = _version;
            _version = _version.Next();
            var change = new DocumentChange(oldVersion, _version, sorted, reason);
            Changed?.Invoke(change);
            return OperationResult.Success(change);
        }
    }

    private static string? Validate(List<TextEdit> sorted, int length)
    {
        for (var i = 0; i < sorted.Count; i++)
        {
            var range = sorted[i].Range;
            if (!range.FitsIn(length))
            {
                return $"Edit range {range} is outside the document (length {length}).";
            }

            if (i == 0)
            {
                continue;
            }

            var previous = sorted[i - 1].Range;
            if (previous.Overlaps(range) || (previous.IsEmpty && range.IsEmpty && previous.Start == range.Start) || previous.End > range.Start)
            {
                return $"Edit ranges {previous} and {range} overlap or share an insertion point.";
            }
        }

        return null;
    }
}
