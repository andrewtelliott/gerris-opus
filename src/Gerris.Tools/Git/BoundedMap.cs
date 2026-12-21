namespace Gerris.Tools.Git;

/// <summary>
/// A thread-safe map that holds at most <c>capacity</c> entries. Adding a new key when full evicts the entry that was
/// added first; replacing the value of a held key changes neither the count nor the eviction order.
/// </summary>
internal sealed class BoundedMap<TKey, TValue>(int capacity)
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, TValue> _entries = new();
    private readonly Queue<TKey> _order = new();

    /// <summary>The value held for <paramref name="key"/>, if any.</summary>
    public bool TryGet(TKey key, out TValue value)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(key, out value!);
        }
    }

    /// <summary>Stores <paramref name="value"/> for <paramref name="key"/>, evicting the oldest entry when full.</summary>
    public void Set(TKey key, TValue value)
    {
        lock (_gate)
        {
            if (_entries.ContainsKey(key))
            {
                _entries[key] = value;
                return;
            }

            if (_entries.Count >= capacity)
            {
                _entries.Remove(_order.Dequeue());
            }

            _entries.Add(key, value);
            _order.Enqueue(key);
        }
    }
}
