namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>Random access within a decoded column, without a per-document delegate.</summary>
internal interface IFlatDocValues<T>
{
    int GetValueRange(int documentId, out int start);
    T GetFlatValue(int index);
}

/// <summary>Values from a query-pinned column, or an owned list for unpinned callers.</summary>
internal readonly ref struct DocValuesView<T>
{
    private readonly IFlatDocValues<T>? _column;
    private readonly IReadOnlyList<T>? _owned;
    private readonly int _start;

    internal DocValuesView(IFlatDocValues<T> column, int documentId)
    {
        _column = column;
        Count = column.GetValueRange(documentId, out _start);
    }

    internal DocValuesView(IReadOnlyList<T> owned)
    {
        _owned = owned;
        Count = owned.Count;
    }

    public int Count { get; }

    public T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            return _column is null ? _owned![index] : _column.GetFlatValue(_start + index);
        }
    }

    public Enumerator GetEnumerator() => new(this);

    internal ref struct Enumerator(DocValuesView<T> values)
    {
        private readonly DocValuesView<T> _values = values;
        private int _index = -1;
        public bool MoveNext() => ++_index < _values.Count;
        public T Current => _values[_index];
    }
}
