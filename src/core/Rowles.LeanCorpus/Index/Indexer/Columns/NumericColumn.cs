using System.Numerics;
using System.Runtime.InteropServices;

namespace Rowles.LeanCorpus.Index.Indexer.Columns;

/// <summary>
/// One append-only numeric field in local document order. Document IDs encode presence,
/// including explicit zeroes. Single-valued fields need no offset table.
/// </summary>
internal sealed class NumericColumn<T>(bool storeDocValues) where T : unmanaged, INumber<T>
{
    private readonly List<int> _documents = [];
    private readonly List<T> _values = [];
    private List<int>? _starts;

    private NumericColumn<T>? _separateDocValues;

    internal NumericColumn<T>? DocValues => _separateDocValues ?? (storeDocValues ? this : null);
    internal IReadOnlyList<int> Documents => _documents;
    internal ReadOnlySpan<T> Values => CollectionsMarshal.AsSpan(_values);
    internal int Count => _documents.Count;

    /// <summary>The memory of every place the lists have, used or not.</summary>
    internal long AllocatedBytes
        => (long)(_documents.Capacity + (_starts?.Capacity ?? 0)) * sizeof(int)
            + (long)_values.Capacity * System.Runtime.CompilerServices.Unsafe.SizeOf<T>()
            + (_separateDocValues?.AllocatedBytes ?? 0);

    internal int Start(int row) => _starts is null ? row : _starts[row];
    internal int End(int row) => row + 1 == Count ? _values.Count : Start(row + 1);
    internal T Last(int row) => _values[End(row) - 1];

    internal void Add(int document, T value, bool store)
    {
        // GeoPoint synthesises latitude and longitude fields. A user numeric field
        // with the same name can have a different usage. Split only on that collision.
        if (store != storeDocValues && _separateDocValues is null)
        {
            _separateDocValues = new NumericColumn<T>(true);
            if (storeDocValues)
            {
                _separateDocValues._documents.AddRange(_documents);
                _separateDocValues._values.AddRange(_values);
                if (_starts is not null)
                    _separateDocValues._starts = [.. _starts];
            }
        }
        if (store)
            _separateDocValues?.Append(document, value);
        Append(document, value);
    }

    /// <summary>Gets the last value added so far, if the most recent document is <paramref name="document"/>.</summary>
    internal bool TryGetLatest(int document, out T value)
    {
        bool found = Count > 0 && _documents[^1] == document;
        value = found ? _values[^1] : default;
        return found;
    }

    private void Append(int document, T value)
    {
        if (Count == 0 || _documents[^1] != document)
        {
            _documents.Add(document);
            _starts?.Add(_values.Count);
        }
        else if (_starts is null)
        {
            _starts = new List<int>(Count);
            for (int i = 0; i < Count; i++)
                _starts.Add(i);
        }
        _values.Add(value);
    }

    private int Find(int document)
        => document < Count && _documents[document] == document ? document : _documents.BinarySearch(document);

    internal bool TrySelect(int document, bool maximum, out T selected)
    {
        int row = Find(document);
        if (row < 0)
        {
            selected = default;
            return false;
        }

        int start = Start(row);
        int end = End(row);
        selected = _values[start];
        for (int i = start + 1; i < end; i++)
        {
            T value = _values[i];
            if (maximum ? value > selected : value < selected)
                selected = value;
        }
        return true;
    }

    internal NumericColumn<T> Remap(ReadOnlySpan<int> permutation)
    {
        var result = new NumericColumn<T>(storeDocValues);
        result._separateDocValues = _separateDocValues?.Remap(permutation);
        result._documents.EnsureCapacity(Count);
        result._values.EnsureCapacity(_values.Count);
        for (int document = 0; document < permutation.Length; document++)
        {
            int row = Find(permutation[document]);
            if (row < 0)
                continue;
            int end = End(row);
            for (int i = Start(row); i < end; i++)
                result.Append(document, _values[i]);
        }
        return result;
    }

    internal ReadOnlySpan<T> DenseValues(int docCount)
        => Count == docCount && _starts is null ? CollectionsMarshal.AsSpan(_values) : default;

    internal void CopyLastValues(Span<T> destination)
    {
        destination.Clear();
        for (int i = 0; i < Count; i++)
            destination[_documents[i]] = Last(i);
    }

    // Called only after all consumers of the original value order have finished.
    internal void SortValues()
    {
        if (_starts is null)
            return;

        var values = CollectionsMarshal.AsSpan(_values);
        for (int i = 0; i < Count; i++)
        {
            int start = Start(i);
            int length = End(i) - start;
            if (length > 1)
                values.Slice(start, length).Sort();
        }
    }
}
