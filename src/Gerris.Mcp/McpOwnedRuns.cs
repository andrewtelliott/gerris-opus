using System.Security.Cryptography;
using Gerris.Core.Results;

namespace Gerris.Mcp;

/// <summary>
/// Session-owned registry of started runs (test runs, builds, programs), keyed by an unguessable ID. A run is
/// visible only to the <see cref="McpSession"/> that added it: another session's ID answers <c>not_found</c>.
/// </summary>
/// <remarks>
/// <para>Bounded: at most <see cref="MaxRuns"/> entries. Adding past the bound drops the oldest finished entry; a
/// running entry is never dropped, so when every entry is running <see cref="Add"/> answers <c>limit_exceeded</c>.</para>
/// <para>The <c>isFinished</c> predicate decides whether an entry may be dropped. It is read under the registry lock and
/// must not block.</para>
/// </remarks>
/// <typeparam name="T">The run value stored per ID, for example a test run wrapper or an execution operation.</typeparam>
public sealed class McpOwnedRuns<T>
    where T : class
{
    /// <summary>Most entries kept at once, running or finished.</summary>
    public const int MaxRuns = 256;

    private const int IdBytes = 16;

    private readonly Func<T, bool> _isFinished;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _sequence;

    /// <param name="isFinished">Whether a stored value has finished and may be dropped when the registry is full.</param>
    public McpOwnedRuns(Func<T, bool> isFinished)
    {
        ArgumentNullException.ThrowIfNull(isFinished);
        _isFinished = isFinished;
    }

    /// <summary>Stores <paramref name="value"/> for <paramref name="owner"/> and returns its new ID.</summary>
    /// <returns><c>limit_exceeded</c> when <see cref="MaxRuns"/> entries are running and none can be dropped.</returns>
    public OperationResult<string> Add(McpSession owner, T value)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(value);
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(IdBytes));
        lock (_gate)
        {
            if (_entries.Count >= MaxRuns && !DropOldestFinished())
            {
                return OperationResult<string>.Failure(ErrorCodes.LimitExceeded, $"At most {MaxRuns} runs are kept; wait for one to finish.");
            }

            _entries.Add(id, new Entry(owner, value, ++_sequence));
        }

        return OperationResult.Success(id);
    }

    /// <summary>Forgets every value <paramref name="owner"/> holds and returns them, so the owner can release them.</summary>
    public IReadOnlyList<T> RemoveAll(McpSession owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            var ids = _entries.Where(pair => ReferenceEquals(pair.Value.Owner, owner)).Select(pair => pair.Key).ToList();
            var values = new List<T>(ids.Count);
            foreach (var id in ids)
            {
                values.Add(_entries[id].Value);
                _entries.Remove(id);
            }

            return values;
        }
    }

    /// <summary>The value stored under <paramref name="id"/> for <paramref name="owner"/>.</summary>
    /// <returns><c>not_found</c> for an unknown ID or one that belongs to another session.</returns>
    public OperationResult<T> Find(McpSession owner, string id)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            return _entries.TryGetValue(id, out var entry) && ReferenceEquals(entry.Owner, owner)
                ? OperationResult.Success(entry.Value)
                : NotFound();
        }
    }

    /// <summary>Forgets <paramref name="id"/> when <paramref name="owner"/> holds it.</summary>
    /// <returns><c>not_found</c> for an unknown ID or one that belongs to another session.</returns>
    public OperationResult<Unit> Remove(McpSession owner, string id)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var entry) && ReferenceEquals(entry.Owner, owner))
            {
                _entries.Remove(id);
                return OperationResult.Success();
            }

            return OperationResult<Unit>.Failure(ErrorCodes.NotFound, "No run with that ID exists for this caller.");
        }
    }

    private bool DropOldestFinished()
    {
        string? oldestId = null;
        var oldest = long.MaxValue;
        foreach (var (id, entry) in _entries)
        {
            if (entry.Sequence < oldest && _isFinished(entry.Value))
            {
                oldest = entry.Sequence;
                oldestId = id;
            }
        }

        if (oldestId is null)
        {
            return false;
        }

        _entries.Remove(oldestId);
        return true;
    }

    private static OperationResult<T> NotFound() =>
        OperationResult<T>.Failure(ErrorCodes.NotFound, "No run with that ID exists for this caller.");

    private sealed record Entry(McpSession Owner, T Value, long Sequence);
}
