using System.Diagnostics.CodeAnalysis;

namespace Olve.Pipelines.Shared;

/// <summary>
/// A thread-safe least-recently-used cache bounded by total weight (an entry's weight comes from <c>weigh</c>; 1 each by
/// default, so the capacity is a count). An entry heavier than the whole capacity is handed back without being kept.
/// </summary>
public sealed class LruCache<TKey, TValue>(long capacity, Func<TValue, long>? weigh = null) where TKey : notnull
{
    private readonly Func<TValue, long> _weigh = weigh ?? (_ => 1);
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _order = new();
    private readonly Lock _gate = new();
    private long _weight;

    public long Capacity => capacity;

    public long Weight
    {
        get
        {
            lock (_gate) return _weight;
        }
    }

    public int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>The cached value, or <paramref name="create"/>'s, kept. <paramref name="create"/> runs outside the lock.</summary>
    public TValue GetOrAdd(TKey key, Func<TKey, TValue> create)
    {
        if (TryGet(key, out var cached))
            return cached;
        var value = create(key);
        Set(key, value);
        return value;
    }

    public void Set(TKey key, TValue value)
    {
        var weight = _weigh(value);
        lock (_gate)
        {
            if (_entries.Remove(key, out var existing))
            {
                _order.Remove(existing);
                _weight -= existing.Value.Weight;
            }

            if (weight > capacity)
                return;
            _entries[key] = _order.AddFirst(new Entry(key, value, weight));
            _weight += weight;
            while (_weight > capacity && _order.Last is { } last)
            {
                _order.RemoveLast();
                _entries.Remove(last.Value.Key);
                _weight -= last.Value.Weight;
            }
        }
    }

    public void Remove(TKey key)
    {
        lock (_gate)
        {
            if (_entries.Remove(key, out var node))
            {
                _order.Remove(node);
                _weight -= node.Value.Weight;
            }
        }
    }

    private sealed record Entry(TKey Key, TValue Value, long Weight);
}
