namespace Gerris.Core.Documents;

/// <summary>
/// Monotonic version of a document's content. Every committed change (including undo and redo) moves to
/// <see cref="Next"/>; versions never roll back, so a stale version can always be detected.
/// </summary>
public readonly record struct DocumentVersion : IComparable<DocumentVersion>
{
    private DocumentVersion(long value) => Value = value;

    public static DocumentVersion Initial { get; } = new(1);

    public long Value { get; }

    public static DocumentVersion FromValue(long value) =>
        value >= 1 ? new DocumentVersion(value) : throw new ArgumentOutOfRangeException(nameof(value), "Versions start at 1.");

    /// <exception cref="OverflowException">The version space is exhausted (never wraps around).</exception>
    public DocumentVersion Next() => new(checked(Math.Max(Value, 0) + 1));

    public int CompareTo(DocumentVersion other) => Value.CompareTo(other.Value);

    public static bool operator <(DocumentVersion left, DocumentVersion right) => left.Value < right.Value;

    public static bool operator >(DocumentVersion left, DocumentVersion right) => left.Value > right.Value;

    public static bool operator <=(DocumentVersion left, DocumentVersion right) => left.Value <= right.Value;

    public static bool operator >=(DocumentVersion left, DocumentVersion right) => left.Value >= right.Value;

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
