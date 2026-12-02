namespace Lit3Mail;

// Thread-safe LRU storage: removing an entry also removes its ordering node.
internal sealed class BoundedCache<TKey, TValue>(int capacity) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> entries = new();
    private readonly LinkedList<(TKey Key, TValue Value)> order = new();

    internal int Count { get { lock (entries) return entries.Count; } }

    internal bool TryGetValue(TKey key, out TValue value)
    {
        lock (entries)
        {
            if (!entries.TryGetValue(key, out var node))
            {
                value = default!;
                return false;
            }
            order.Remove(node);
            order.AddLast(node);
            value = node.Value.Value;
            return true;
        }
    }

    internal bool ContainsKey(TKey key) => TryGetValue(key, out _);

    internal bool TryAdd(TKey key, TValue value)
    {
        lock (entries)
        {
            if (entries.TryGetValue(key, out var existing))
            {
                order.Remove(existing);
                order.AddLast(existing);
                return false;
            }
            entries.Add(key, order.AddLast((key, value)));
            while (entries.Count > capacity && order.First is { } oldest)
            {
                entries.Remove(oldest.Value.Key);
                order.RemoveFirst();
            }
            return true;
        }
    }

    internal bool TryRemove(TKey key, out TValue value)
    {
        lock (entries)
        {
            if (!entries.Remove(key, out var node))
            {
                value = default!;
                return false;
            }
            order.Remove(node);
            value = node.Value.Value;
            return true;
        }
    }
}
