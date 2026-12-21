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
/// <para>
/// The <c>release</c> callback runs once for every entry that leaves the registry: when it is dropped to make room, when
/// it is <see cref="Remove"/>d, and when its owner ends (<see cref="ReleaseOwnedBy"/>). It runs outside the lock.
/// </para>
/// </remarks>
/// <typeparam name="T">The run value stored per ID, for example a test run wrapper or an execution operation.</typeparam>
public sealed class McpOwnedRuns<T>
    where T : class
{
    /// <summary>Most entries kept at once, running or finished.</summary>
    public const int MaxRuns = 256;

    private const int IdBytes = 16;

    private readonly Func<T, bool> _isFinished;
    private readonly Action<T>? _release;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _sequence;

    /// <param name="isFinished">Whether a stored value has finished and may be dropped when the registry is full.</param>
    /// <param name="release">Frees what a stored value holds (for example its results directory); null when there is nothing to free.</param>
    public McpOwnedRuns(Func<T, bool> isFinished, Action<T>? release = null)
    {
        ArgumentNullException.ThrowIfNull(isFinished);
        _isFinished = isFinished;
        _release = release;
    }

    /// <summary>Stores <paramref name="value"/> for <paramref name="owner"/> and returns its new ID.</summary>
    /// <returns><c>limit_exceeded</c> when <see cref="MaxRuns"/> entries are running and none can be dropped.</returns>
    public OperationResult<string> Add(McpSession owner, T value)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(value);
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(IdBytes));
        T? dropped = null;
        lock (_gate)
        {
            if (_entries.Count >= MaxRuns && !TryDropOldestFinished(out dropped))
            {
                return OperationResult<string>.Failure(ErrorCodes.LimitExceeded, $"At most {MaxRuns} runs are kept; wait for one to finish.");
            }

            _entries.Add(id, new Entry(owner, value, ++_sequence));
        }

        if (dropped is not null)
        {
            _release?.Invoke(dropped);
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

    /// <summary>Forgets <paramref name="id"/> when <paramref name="owner"/> holds it, and releases it.</summary>
    /// <returns><c>not_found</c> for an unknown ID or one that belongs to another session.</returns>
    public OperationResult<Unit> Remove(McpSession owner, string id)
    {
        ArgumentNullException.ThrowIfNull(owner);
        T? removed = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var entry) && ReferenceEquals(entry.Owner, owner))
            {
                _entries.Remove(id);
                removed = entry.Value;
            }
        }

        if (removed is null)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.NotFound, "No run with that ID exists for this caller.");
        }

        _release?.Invoke(removed);
        return OperationResult.Success();
    }

    /// <summary>The entries <paramref name="owner"/> holds with their IDs, oldest first.</summary>
    public IReadOnlyList<(string Id, T Value)> List(McpSession owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            return [.. _entries
                .Where(pair => ReferenceEquals(pair.Value.Owner, owner))
                .OrderBy(pair => pair.Value.Sequence)
                .Select(pair => (pair.Key, pair.Value.Value))];
        }
    }

    /// <summary>Forgets and releases every entry <paramref name="owner"/> holds; called when the owning session ends.</summary>
    public void ReleaseOwnedBy(McpSession owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        List<T> released = [];
        lock (_gate)
        {
            foreach (var id in _entries.Where(e => ReferenceEquals(e.Value.Owner, owner)).Select(e => e.Key).ToList())
            {
                released.Add(_entries[id].Value);
                _entries.Remove(id);
            }
        }

        foreach (var value in released)
        {
            _release?.Invoke(value);
        }
    }

    private bool TryDropOldestFinished(out T? dropped)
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
            dropped = null;
            return false;
        }

        dropped = _entries[oldestId].Value;
        _entries.Remove(oldestId);
        return true;
    }

    private static OperationResult<T> NotFound() =>
        OperationResult<T>.Failure(ErrorCodes.NotFound, "No run with that ID exists for this caller.");

    private sealed record Entry(McpSession Owner, T Value, long Sequence);
}
