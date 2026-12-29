namespace Rowles.LeanCorpus.Search;

/// <summary>Keeps the best items of many, so that only those have to be sorted.</summary>
/// <param name="limit">How many items to keep, at least one.</param>
/// <param name="order">The order of the items, best first.</param>
internal sealed class BestList<T>(int limit, Comparison<T> order)
{
    // The worst item that is kept comes first.
    private readonly PriorityQueue<T, T> _items = new(Comparer<T>.Create((left, right) => order(right, left)));

    /// <summary>Whether another item has to replace one that is kept.</summary>
    internal bool IsFull => _items.Count >= limit;

    /// <summary>The worst item that is kept.</summary>
    internal T Worst => _items.Peek();

    internal void Add(T item)
    {
        if (!IsFull)
            _items.Enqueue(item, item);
        else if (order(item, Worst) < 0)
            _items.DequeueEnqueue(item, item);
    }

    /// <summary>Takes the items out, best first.</summary>
    internal List<T> ToSortedList()
    {
        var sorted = new List<T>(_items.Count);
        while (_items.TryDequeue(out T? item, out _))
            sorted.Add(item);
        sorted.Reverse();
        return sorted;
    }
}
