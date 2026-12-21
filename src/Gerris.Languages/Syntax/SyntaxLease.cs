using Gerris.Core.Documents;

namespace Gerris.Languages.Syntax;

/// <summary>
/// A syntax tree shared by a <see cref="SyntaxSession"/> and the leases handed out for it. The session holds one
/// reference while the tree is current; the native tree is deleted when the last reference is released.
/// </summary>
internal sealed class SharedSyntaxTree(SyntaxTree tree, DocumentVersion version)
{
    private int _references = 1;

    public SyntaxTree Tree { get; } = tree;

    public DocumentVersion Version { get; } = version;

    /// <summary>Adds a reference; only called while a reference is already held, so the count never returns from zero.</summary>
    public void Retain() => Interlocked.Increment(ref _references);

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            Tree.Dispose();
        }
    }
}

/// <summary>
/// A reference to a syntax tree of one document version, returned by <see cref="SyntaxSession.RequestAsync"/>. The tree
/// stays valid until the lease is disposed, even when a newer version has replaced it in the session. Dispose it when
/// done; <see cref="Dispose"/> is idempotent.
/// </summary>
public sealed class SyntaxLease : IDisposable
{
    private SharedSyntaxTree? _shared;

    internal SyntaxLease(SharedSyntaxTree shared) => _shared = shared;

    /// <summary>The document version the tree was parsed from.</summary>
    /// <exception cref="ObjectDisposedException">The lease is disposed.</exception>
    public DocumentVersion Version => Shared.Version;

    /// <summary>The parsed tree, valid until this lease is disposed.</summary>
    /// <exception cref="ObjectDisposedException">The lease is disposed.</exception>
    public SyntaxTree Tree => Shared.Tree;

    private SharedSyntaxTree Shared => Volatile.Read(ref _shared) ?? throw new ObjectDisposedException(nameof(SyntaxLease));

    /// <summary>Releases this reference; the tree is deleted when no lease and no session still hold it.</summary>
    public void Dispose() => Interlocked.Exchange(ref _shared, null)?.Release();
}
