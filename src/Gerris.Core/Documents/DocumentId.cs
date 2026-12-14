using Gerris.Core.Paths;

namespace Gerris.Core.Documents;

/// <summary>
/// Identity of a workspace document: the comparison key of its canonical workspace path under the workspace's
/// <see cref="PathRules"/>. Two ids are equal exactly when they denote the same file; <see cref="Path"/> keeps
/// the display form it was created from.
/// </summary>
public readonly struct DocumentId : IEquatable<DocumentId>
{
    private DocumentId(string key, WorkspacePath path)
    {
        Key = key;
        Path = path;
    }

    /// <summary>Stable comparison key (ordinal). Serializable; never shown to users.</summary>
    public string Key { get; }

    public WorkspacePath Path { get; }

    public static DocumentId For(WorkspacePath path, PathRules rules) => new(rules.Key(path), path);

    public static DocumentId For(string relativePath, PathRules rules) => For(WorkspacePath.Parse(relativePath, rules), rules);

    public bool Equals(DocumentId other) => string.Equals(Key, other.Key, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is DocumentId other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Key ?? string.Empty);

    public static bool operator ==(DocumentId left, DocumentId right) => left.Equals(right);

    public static bool operator !=(DocumentId left, DocumentId right) => !left.Equals(right);

    public override string ToString() => Path.Value;
}
