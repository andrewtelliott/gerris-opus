using System.Security.Cryptography;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;

namespace Gerris.Mcp;

/// <summary>
/// The edit transactions one MCP session has open (G-277). Ids are random 128-bit values issued by this store, so one
/// session cannot name another session's transaction (<c>not_found</c>). At most <see cref="MaxOpen"/> transactions are
/// open at once. A transaction is released when it is committed, rolled back, or its session is disposed.
/// </summary>
internal sealed class McpTransactions : IDisposable
{
    /// <summary>Upper bound on open transactions per session; bounds the staged text a session can hold.</summary>
    public const int MaxOpen = 8;

    private readonly Dictionary<string, OpenTransaction> _open = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>Number of transactions this session holds open right now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _open.Count;
            }
        }
    }

    /// <summary>
    /// Takes ownership of a staged transaction and issues its id. On failure the caller still owns
    /// <paramref name="transaction"/> and must dispose it.
    /// </summary>
    public OperationResult<string> Add(EditTransaction transaction, Workspace workspace, IReadOnlyList<string> paths)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_open.Count >= MaxOpen)
            {
                return OperationResult<string>.Failure(
                    ErrorCodes.LimitExceeded,
                    $"At most {MaxOpen} transactions can be open; commit or roll back one first.",
                    new Dictionary<string, string> { ["maxOpen"] = MaxOpen.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            }

            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _open.Add(id, new OpenTransaction(transaction, workspace, paths));
            return OperationResult<string>.Success(id);
        }
    }

    /// <summary>
    /// Finds an open transaction. <c>not_found</c> for an id this session did not issue (or already released);
    /// <c>invalid_state</c> with <c>reason=stale_workspace</c> when its workspace was closed since staging.
    /// </summary>
    public OperationResult<OpenTransaction> Find(string id)
    {
        lock (_gate)
        {
            if (!_open.TryGetValue(id, out var open))
            {
                return OperationResult<OpenTransaction>.Failure(ErrorCodes.NotFound, "Transaction id is not known to this session.");
            }

            return open.Workspace.IsClosed
                ? OperationResult<OpenTransaction>.Failure(
                    ErrorCodes.InvalidState,
                    "The workspace this transaction was staged in is no longer open; roll the transaction back.",
                    new Dictionary<string, string> { ["reason"] = "stale_workspace" })
                : OperationResult<OpenTransaction>.Success(open);
        }
    }

    /// <summary>
    /// Forgets a transaction and discards its stage. Works even when its workspace has closed, so a stale transaction
    /// can always be rolled back. Returns false when the id is not open.
    /// </summary>
    public bool Release(string id)
    {
        lock (_gate)
        {
            if (!_open.Remove(id, out var open))
            {
                return false;
            }

            open.Transaction.Dispose();
            return true;
        }
    }

    /// <summary>Discards every open stage; called when the session ends.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var open in _open.Values)
            {
                open.Transaction.Dispose();
            }

            _open.Clear();
        }
    }
}

/// <summary>One open transaction: its stage, the workspace it was staged in, and its documents in staging order.</summary>
internal sealed record OpenTransaction(EditTransaction Transaction, Workspace Workspace, IReadOnlyList<string> Paths);
