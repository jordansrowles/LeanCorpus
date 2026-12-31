namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Manages pending deletes with O(1) deduplication via a content-hashed index.
/// Replaces the O(n²) linear scan in <see cref="IndexWriter.QueueDelete"/>.
/// </summary>
internal sealed class PendingDeleteQueue
{
    /// <summary>Sequence used when a caller does not order the delete: it applies to every document.</summary>
    internal const long Unordered = long.MaxValue;

    private readonly List<DeleteTerm> _ordered = [];
    private readonly List<QueryDelete> _queries = [];
    private readonly Dictionary<DeleteKey, int> _index = new(DeleteKeyComparer.Instance);
    private readonly Dictionary<int, byte[]> _prefixCache = new();

    /// <summary>Number of queued term and query deletes.</summary>
    public int Count => _ordered.Count + _queries.Count;

    /// <summary>
    /// Queues a term delete numbered <paramref name="sequence"/>. A repeated delete of the
    /// same (field, term) keeps one entry and records the latest number of each kind, because a
    /// later delete covers every document an earlier one of the same kind does.
    /// </summary>
    /// <returns><see langword="true"/> when the queue changed.</returns>
    internal bool Queue(int fieldOrdinal, byte[] termUtf8, byte[] prefixUtf8, bool isSoftDelete, long sequence = Unordered)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequence);
        var key = new DeleteKey(fieldOrdinal, termUtf8);

        if (_index.TryGetValue(key, out int existingIdx))
        {
            var existing = _ordered[existingIdx];
            var updated = isSoftDelete
                ? existing with { SoftSequence = Math.Max(existing.SoftSequence, sequence) }
                : existing with { HardSequence = Math.Max(existing.HardSequence, sequence) };
            if (updated == existing)
                return false;
            _ordered[existingIdx] = updated;
            return true;
        }

        int idx = _ordered.Count;
        _ordered.Add(new DeleteTerm(
            fieldOrdinal, termUtf8, prefixUtf8,
            HardSequence: isSoftDelete ? 0 : sequence,
            SoftSequence: isSoftDelete ? sequence : 0));
        _index[key] = idx;
        _prefixCache[fieldOrdinal] = prefixUtf8;
        return true;
    }

    /// <summary>Queues a delete of every document matching <paramref name="query"/> admitted before <paramref name="sequence"/>.</summary>
    internal void QueueQuery(Search.Query query, bool isSoftDelete, long sequence)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequence);
        _queries.Add(new QueryDelete(query, sequence, isSoftDelete));
    }

    /// <summary>Adds everything in <paramref name="later"/>, whose deletes were all queued after the ones here.</summary>
    internal void Append(PendingDeleteQueue later)
    {
        foreach (var term in later._ordered)
        {
            if (term.HardSequence > 0)
                Queue(term.FieldOrdinal, term.TermUtf8, term.FieldPrefixUtf8, isSoftDelete: false, term.HardSequence);
            if (term.SoftSequence > 0)
                Queue(term.FieldOrdinal, term.TermUtf8, term.FieldPrefixUtf8, isSoftDelete: true, term.SoftSequence);
        }

        _queries.AddRange(later._queries);
    }

    /// <summary>
    /// Returns the ordered term list for <see cref="DeletionApplier"/>.
    /// Callers must not mutate the list or its elements.
    /// </summary>
    internal List<DeleteTerm> GetOrderedList() => _ordered;

    /// <summary>Returns the queued query deletes in queue order. Callers must not mutate the list.</summary>
    internal List<QueryDelete> GetQueryDeletes() => _queries;

    /// <summary>Returns a cached prefix for the given field ordinal.</summary>
    internal byte[]? GetPrefix(int fieldOrdinal) =>
        _prefixCache.TryGetValue(fieldOrdinal, out var prefix) ? prefix : null;

    /// <summary>Clears the queue and the hash index.</summary>
    internal void Clear()
    {
        _ordered.Clear();
        _queries.Clear();
        _index.Clear();
        _prefixCache.Clear();
    }
}

/// <summary>
/// Content-keyed (field ordinal, UTF-8 term bytes) for the delete hash index.
/// Equality is determined by ordinal match + byte-content match,
/// not array-reference identity.
/// </summary>
internal readonly struct DeleteKey : IEquatable<DeleteKey>
{
    public readonly int FieldOrdinal;
    public readonly byte[] TermUtf8;

    public DeleteKey(int fieldOrdinal, byte[] termUtf8)
    {
        FieldOrdinal = fieldOrdinal;
        TermUtf8 = termUtf8;
    }
    
    public bool Equals(DeleteKey other) =>
        FieldOrdinal == other.FieldOrdinal &&
        TermUtf8.AsSpan().SequenceEqual(other.TermUtf8);

    public override bool Equals(object? obj) => obj is DeleteKey other && Equals(other);

    public override int GetHashCode()
    {
        int hash = FieldOrdinal;
        // FNV-1a content hash on the term bytes
        foreach (byte b in TermUtf8)
        {
            hash ^= b;
            hash *= 16777619;
        }
        return hash;
    }
}

internal sealed class DeleteKeyComparer : IEqualityComparer<DeleteKey>
{
    public static readonly DeleteKeyComparer Instance = new();

    public bool Equals(DeleteKey x, DeleteKey y) => x.Equals(y);
    public int GetHashCode(DeleteKey obj) => obj.GetHashCode();
}
