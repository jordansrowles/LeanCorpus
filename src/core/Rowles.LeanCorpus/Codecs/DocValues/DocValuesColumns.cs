using System.Collections;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Util;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>Immutable, document-addressable view over one packed numeric DocValues field.</summary>
internal sealed class NumericDocValuesColumn
{
    private readonly IndexInput _input;
    private readonly long _minimumBits;
    private readonly int _bitsPerValue;
    private readonly long _packedDataOffset;

    internal NumericDocValuesColumn(
        IndexInput input,
        int documentCount,
        long minimumBits,
        int bitsPerValue,
        long packedDataOffset,
        RoaringBitmap? presence)
    {
        _input = input;
        DocumentCount = documentCount;
        _minimumBits = minimumBits;
        _bitsPerValue = bitsPerValue;
        _packedDataOffset = packedDataOffset;
        Presence = presence;
    }

    /// <summary>Gets the estimated bytes this column holds in memory, excluding the mapped file.</summary>
    internal long HeldBytes => Presence is null ? 0 : RetainedSize.OfArray((DocumentCount + 7L) / 8, sizeof(byte));

    internal int DocumentCount { get; }
    internal RoaringBitmap? Presence { get; }

    internal bool TryGetValue(int documentId, out double value)
    {
        if ((uint)documentId >= (uint)DocumentCount || Presence is not null && !Presence.Contains(documentId))
        {
            value = default;
            return false;
        }

        value = GetValue(documentId);
        return true;
    }

    internal double GetValue(int documentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(documentId, DocumentCount);
        ulong delta = _bitsPerValue == 0
            ? 0
            : _input.ReadPackedUnsigned(_packedDataOffset, documentId, _bitsPerValue);
        long bits = unchecked((long)((ulong)_minimumBits + delta));
        return BitConverter.Int64BitsToDouble(bits);
    }

    /// <summary>
    /// As <see cref="TryGetValue"/>, for a caller that already owns a segment or query lease on the column's file.
    /// </summary>
    internal bool TryGetValueUnderLease(int documentId, out double value)
    {
        if ((uint)documentId >= (uint)DocumentCount || Presence is not null && !Presence.Contains(documentId))
        {
            value = default;
            return false;
        }

        ulong delta = _bitsPerValue == 0
            ? 0
            : _input.ReadPackedUnsignedUnderLease(_packedDataOffset, documentId, _bitsPerValue);
        value = BitConverter.Int64BitsToDouble(unchecked((long)((ulong)_minimumBits + delta)));
        return true;
    }

    /// <summary>Gets the number of documents that have a value.</summary>
    internal int ValueCount => Presence?.Cardinality ?? DocumentCount;

    internal double[] Materialise()
    {
        var values = new double[DocumentCount];
        for (int documentId = 0; documentId < values.Length; documentId++)
            values[documentId] = GetValue(documentId);
        return values;
    }
}

/// <summary>Immutable, document-addressable view over one packed Int64 DocValues field.</summary>
internal sealed class Int64DocValuesColumn
{
    private readonly IndexInput _input;
    private readonly long _minimum;
    private readonly int _bitsPerValue;
    private readonly long _packedDataOffset;

    internal Int64DocValuesColumn(
        IndexInput input,
        int documentCount,
        long minimum,
        int bitsPerValue,
        long packedDataOffset,
        RoaringBitmap? presence)
    {
        _input = input;
        DocumentCount = documentCount;
        _minimum = minimum;
        _bitsPerValue = bitsPerValue;
        _packedDataOffset = packedDataOffset;
        Presence = presence;
    }

    /// <summary>Gets the estimated bytes this column holds in memory, excluding the mapped file.</summary>
    internal long HeldBytes => Presence is null ? 0 : RetainedSize.OfArray((DocumentCount + 7L) / 8, sizeof(byte));

    internal int DocumentCount { get; }
    internal RoaringBitmap? Presence { get; }

    internal bool TryGetValue(int documentId, out long value)
    {
        if ((uint)documentId >= (uint)DocumentCount || Presence is not null && !Presence.Contains(documentId))
        {
            value = default;
            return false;
        }

        value = GetValue(documentId);
        return true;
    }

    internal long GetValue(int documentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(documentId, DocumentCount);
        ulong delta = _bitsPerValue == 0
            ? 0
            : _input.ReadPackedUnsigned(_packedDataOffset, documentId, _bitsPerValue);
        return unchecked((long)((ulong)_minimum + delta));
    }

    /// <summary>
    /// As <see cref="TryGetValue"/>, for a caller that already owns a segment or query lease on the column's file.
    /// </summary>
    internal bool TryGetValueUnderLease(int documentId, out long value)
    {
        if ((uint)documentId >= (uint)DocumentCount || Presence is not null && !Presence.Contains(documentId))
        {
            value = default;
            return false;
        }

        ulong delta = _bitsPerValue == 0
            ? 0
            : _input.ReadPackedUnsignedUnderLease(_packedDataOffset, documentId, _bitsPerValue);
        value = unchecked((long)((ulong)_minimum + delta));
        return true;
    }

    /// <summary>Gets the number of documents that have a value.</summary>
    internal int ValueCount => Presence?.Cardinality ?? DocumentCount;

    internal long[] Materialise()
    {
        var values = new long[DocumentCount];
        for (int documentId = 0; documentId < values.Length; documentId++)
            values[documentId] = GetValue(documentId);
        return values;
    }
}

/// <summary>Immutable sorted DocValues column retaining packed local ordinals.</summary>
internal sealed class SortedDocValuesColumn
{
    private readonly IndexInput _input;
    private readonly string[] _terms;
    private readonly int _bitsPerOrdinal;
    private readonly long _packedDataOffset;

    internal SortedDocValuesColumn(
        IndexInput input,
        int documentCount,
        string[] terms,
        int bitsPerOrdinal,
        long packedDataOffset,
        RoaringBitmap? presence)
    {
        _input = input;
        DocumentCount = documentCount;
        _terms = terms;
        _bitsPerOrdinal = bitsPerOrdinal;
        _packedDataOffset = packedDataOffset;
        Presence = presence;
    }

    /// <summary>Gets the estimated bytes this column holds in memory, excluding the mapped file.</summary>
    internal long HeldBytes => RetainedSize.OfStrings(_terms)
        + (Presence is null ? 0 : RetainedSize.OfArray((DocumentCount + 7L) / 8, sizeof(byte)));

    internal int DocumentCount { get; }
    internal int ValueCount => _terms.Length;
    internal RoaringBitmap? Presence { get; }

    internal bool TryGetOrdinal(int documentId, out int ordinal)
    {
        if ((uint)documentId >= (uint)DocumentCount || Presence is not null && !Presence.Contains(documentId))
        {
            ordinal = -1;
            return false;
        }

        ordinal = GetOrdinal(documentId);
        return true;
    }

    internal int GetOrdinal(int documentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(documentId, DocumentCount);
        if (_bitsPerOrdinal == 0)
            return 0;

        ulong ordinal = _input.ReadPackedUnsigned(_packedDataOffset, documentId, _bitsPerOrdinal);
        if (ordinal >= (ulong)_terms.Length)
            throw new InvalidDataException($"Sorted DocValues ordinal {ordinal} is outside its {_terms.Length}-term dictionary.");
        return (int)ordinal;
    }

    internal string GetValue(int documentId)
    {
        int ordinal = GetOrdinal(documentId);
        if (Presence is not null && !Presence.Contains(documentId))
            return string.Empty;
        return (uint)ordinal < (uint)_terms.Length ? _terms[ordinal] : string.Empty;
    }

    internal string[] CopyTerms() => (string[])_terms.Clone();

    internal string[] Materialise()
    {
        var values = new string[DocumentCount];
        for (int documentId = 0; documentId < values.Length; documentId++)
            values[documentId] = GetValue(documentId);
        return values;
    }
}

/// <summary>Immutable sorted-set column with one term table and a flat local-ordinal vector.</summary>
internal sealed class SortedSetDocValuesColumn : IFlatDocValues<string>
{
    private readonly string[] _terms;
    private readonly int[] _documentStarts;
    private readonly int[] _ordinals;

    internal SortedSetDocValuesColumn(string[] terms, int[] documentStarts, int[] ordinals)
    {
        _terms = terms;
        _documentStarts = documentStarts;
        _ordinals = ordinals;
    }

    /// <summary>Gets the estimated bytes this column holds in memory, excluding the mapped file.</summary>
    internal long HeldBytes => RetainedSize.OfStrings(_terms)
        + RetainedSize.OfArray(_documentStarts.LongLength, sizeof(int))
        + RetainedSize.OfArray(_ordinals.LongLength, sizeof(int));

    internal int DocumentCount => _documentStarts.Length - 1;
    internal int ValueCount => _terms.Length;
    internal bool HasValues(int documentId)
        => (uint)documentId < (uint)DocumentCount
            && _documentStarts[documentId] < _documentStarts[documentId + 1];

    /// <summary>Returns a document's local ordinals as a view of the column; empty when it has none.</summary>
    /// <remarks>The span borrows the column's array and must not outlive the caller's lease or pin.</remarks>
    internal ReadOnlySpan<int> GetOrdinalSpan(int documentId)
    {
        if ((uint)documentId >= (uint)DocumentCount)
            return [];
        int start = _documentStarts[documentId];
        return _ordinals.AsSpan(start, _documentStarts[documentId + 1] - start);
    }

    public int GetValueRange(int documentId, out int start)
    {
        if ((uint)documentId >= (uint)DocumentCount)
        {
            start = 0;
            return 0;
        }
        start = _documentStarts[documentId];
        return _documentStarts[documentId + 1] - start;
    }

    public string GetFlatValue(int index) => _terms[_ordinals[index]];

    /// <summary>Whether a document has a value in the single-value column and none here. Read once for each column.</summary>
    internal bool LacksValuesOf(SortedDocValuesColumn single)
    {
        if (_lacksValuesOfSingle is { } known)
            return known;

        bool lacks = false;
        if (DocumentStarts.CountNonEmpty(_documentStarts, ref _documentsWithValues) < DocumentCount)
        {
            for (int documentId = 0; documentId < DocumentCount && !lacks; documentId++)
                lacks = !HasValues(documentId) && single.TryGetOrdinal(documentId, out _);
        }

        _lacksValuesOfSingle = lacks;
        return lacks;
    }
    private bool? _lacksValuesOfSingle;

    /// <summary>Whether any document has more than one value.</summary>
    internal bool HasRepeatedValues => _ordinals.Length > DocumentStarts.CountNonEmpty(_documentStarts, ref _documentsWithValues);
    private int _documentsWithValues = -1;

    /// <summary>Gets the first or last value of a document that has at least one.</summary>
    internal string GetBoundaryValue(int documentId, bool last)
        => _terms[_ordinals[last ? _documentStarts[documentId + 1] - 1 : _documentStarts[documentId]]];

    internal IReadOnlyList<int> GetOrdinals(int documentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(documentId, DocumentCount);
        int start = _documentStarts[documentId];
        int count = _documentStarts[documentId + 1] - start;
        return count == 0 ? Array.Empty<int>() : new DocValuesSlice<int>(count, index => _ordinals[start + index]);
    }

    internal IReadOnlyList<string> GetValues(int documentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(documentId, DocumentCount);
        int start = _documentStarts[documentId];
        int count = _documentStarts[documentId + 1] - start;
        return count == 0
            ? Array.Empty<string>()
            : new DocValuesSlice<string>(count, index => _terms[_ordinals[start + index]]);
    }

    /// <summary>Copies the values of a document to where merging collects them.</summary>
    internal void CopyValues(int documentId, MultiValueColumn<string> target, int targetDocumentId)
    {
        int start = _documentStarts[documentId];
        var values = target.Add(targetDocumentId, _documentStarts[documentId + 1] - start);
        for (int i = 0; i < values.Length; i++)
            values[i] = _terms[_ordinals[start + i]];
    }

    internal string[] CopyTerms() => (string[])_terms.Clone();

    internal string[][] Materialise()
    {
        var values = new string[DocumentCount][];
        for (int documentId = 0; documentId < values.Length; documentId++)
            values[documentId] = GetValues(documentId).ToArray();
        return values;
    }
}

/// <summary>Reads the array that says where each document's values start.</summary>
internal static class DocumentStarts
{
    /// <summary>Counts the documents that have at least one value, once for each column.</summary>
    internal static int CountNonEmpty(int[] starts, ref int known)
    {
        if (known >= 0)
            return known;

        int count = 0;
        for (int i = 1; i < starts.Length; i++)
        {
            if (starts[i] > starts[i - 1])
                count++;
        }

        return known = count;
    }
}

/// <summary>Immutable sorted-numeric column backed by packed values and document offsets.</summary>
internal sealed class SortedNumericDocValuesColumn : IFlatDocValues<double>
{
    private readonly IndexInput _input;
    private readonly int[] _documentStarts;
    private readonly long _minimumBits;
    private readonly int _bitsPerValue;
    private readonly long _packedDataOffset;

    internal SortedNumericDocValuesColumn(
        IndexInput input,
        int[] documentStarts,
        long minimumBits,
        int bitsPerValue,
        long packedDataOffset)
    {
        _input = input;
        _documentStarts = documentStarts;
        _minimumBits = minimumBits;
        _bitsPerValue = bitsPerValue;
        _packedDataOffset = packedDataOffset;
    }

    /// <summary>Gets the estimated bytes this column holds in memory, excluding the mapped file.</summary>
    internal long HeldBytes => RetainedSize.OfArray(_documentStarts.LongLength, sizeof(int));

    internal int DocumentCount => _documentStarts.Length - 1;
    internal int DocumentsWithValues => DocumentStarts.CountNonEmpty(_documentStarts, ref _documentsWithValues);
    private int _documentsWithValues = -1;
    internal bool HasValues(int documentId)
        => (uint)documentId < (uint)DocumentCount
            && _documentStarts[documentId] < _documentStarts[documentId + 1];

    /// <summary>Returns a document's value count and the flat index of its first value; zero when it has none.</summary>
    public int GetValueRange(int documentId, out int firstValueIndex)
    {
        if ((uint)documentId >= (uint)DocumentCount)
        {
            firstValueIndex = 0;
            return 0;
        }

        firstValueIndex = _documentStarts[documentId];
        return _documentStarts[documentId + 1] - firstValueIndex;
    }

    internal IReadOnlyList<double> GetValues(int documentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(documentId, DocumentCount);
        int start = _documentStarts[documentId];
        int count = _documentStarts[documentId + 1] - start;
        return count == 0
            ? Array.Empty<double>()
            : new DocValuesSlice<double>(count, index => GetFlatValue(start + index));
    }

    /// <summary>Copies the values of a document to where merging collects them.</summary>
    internal void CopyValues(int documentId, MultiValueColumn<double> target, int targetDocumentId)
    {
        int start = _documentStarts[documentId];
        var values = target.Add(targetDocumentId, _documentStarts[documentId + 1] - start);
        for (int i = 0; i < values.Length; i++)
            values[i] = GetFlatValue(start + i);
    }

    public double GetFlatValue(int valueIndex)
    {
        ulong delta = _bitsPerValue == 0 ? 0 : _input.ReadPackedUnsigned(_packedDataOffset, valueIndex, _bitsPerValue);
        return BitConverter.Int64BitsToDouble(unchecked((long)((ulong)_minimumBits + delta)));
    }

    /// <summary>Whether a document has NaN beside another value. Read once for each column.</summary>
    internal bool HasNaNAmongRepeatedValues()
    {
        if (_hasNaNAmongRepeatedValues is { } known)
            return known;

        bool found = false;
        if (_documentStarts[^1] > DocumentsWithValues)
        {
            for (int documentId = 0; documentId < DocumentCount && !found; documentId++)
                found = GetValueRange(documentId, out int first) > 1 && double.IsNaN(GetFlatValue(first));
        }

        _hasNaNAmongRepeatedValues = found;
        return found;
    }
    private bool? _hasNaNAmongRepeatedValues;

    internal double[][] Materialise()
    {
        var values = new double[DocumentCount][];
        for (int documentId = 0; documentId < values.Length; documentId++)
            values[documentId] = GetValues(documentId).ToArray();
        return values;
    }
}

/// <summary>Immutable sorted Int64 column backed by packed values and document offsets.</summary>
internal sealed class Int64SortedNumericDocValuesColumn : IFlatDocValues<long>
{
    private readonly IndexInput _input;
    private readonly int[] _documentStarts;
    private readonly long _minimum;
    private readonly int _bitsPerValue;
    private readonly long _packedDataOffset;

    internal Int64SortedNumericDocValuesColumn(
        IndexInput input,
        int[] documentStarts,
        long minimum,
        int bitsPerValue,
        long packedDataOffset)
    {
        _input = input;
        _documentStarts = documentStarts;
        _minimum = minimum;
        _bitsPerValue = bitsPerValue;
        _packedDataOffset = packedDataOffset;
    }

    /// <summary>Gets the estimated bytes this column holds in memory, excluding the mapped file.</summary>
    internal long HeldBytes => RetainedSize.OfArray(_documentStarts.LongLength, sizeof(int));

    internal int DocumentCount => _documentStarts.Length - 1;
    internal int DocumentsWithValues => DocumentStarts.CountNonEmpty(_documentStarts, ref _documentsWithValues);
    private int _documentsWithValues = -1;
    internal bool HasValues(int documentId)
        => (uint)documentId < (uint)DocumentCount
            && _documentStarts[documentId] < _documentStarts[documentId + 1];

    /// <summary>Returns a document's value count and the flat index of its first value; zero when it has none.</summary>
    public int GetValueRange(int documentId, out int firstValueIndex)
    {
        if ((uint)documentId >= (uint)DocumentCount)
        {
            firstValueIndex = 0;
            return 0;
        }

        firstValueIndex = _documentStarts[documentId];
        return _documentStarts[documentId + 1] - firstValueIndex;
    }

    internal IReadOnlyList<long> GetValues(int documentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(documentId, DocumentCount);
        int start = _documentStarts[documentId];
        int count = _documentStarts[documentId + 1] - start;
        return count == 0
            ? Array.Empty<long>()
            : new DocValuesSlice<long>(count, index => GetFlatValue(start + index));
    }

    /// <summary>Copies the values of a document to where merging collects them.</summary>
    internal void CopyValues(int documentId, MultiValueColumn<long> target, int targetDocumentId)
    {
        int start = _documentStarts[documentId];
        var values = target.Add(targetDocumentId, _documentStarts[documentId + 1] - start);
        for (int i = 0; i < values.Length; i++)
            values[i] = GetFlatValue(start + i);
    }

    public long GetFlatValue(int valueIndex)
    {
        ulong delta = _bitsPerValue == 0 ? 0 : _input.ReadPackedUnsigned(_packedDataOffset, valueIndex, _bitsPerValue);
        return unchecked((long)((ulong)_minimum + delta));
    }

    internal long[][] Materialise()
    {
        var values = new long[DocumentCount][];
        for (int documentId = 0; documentId < values.Length; documentId++)
            values[documentId] = GetValues(documentId).ToArray();
        return values;
    }
}

/// <summary>Immutable binary column backed by mapped offsets and one payload range.</summary>
internal sealed class BinaryDocValuesColumn
{
    private readonly IndexInput _input;
    private readonly int[] _documentStarts;
    private readonly int[] _valueByteOffsets;
    private readonly long _payloadOffset;

    internal BinaryDocValuesColumn(
        IndexInput input,
        int[] documentStarts,
        int[] valueByteOffsets,
        long payloadOffset)
    {
        _input = input;
        _documentStarts = documentStarts;
        _valueByteOffsets = valueByteOffsets;
        _payloadOffset = payloadOffset;
    }

    /// <summary>Gets the estimated bytes this column holds in memory, excluding the mapped file.</summary>
    internal long HeldBytes => RetainedSize.OfArray(_documentStarts.LongLength, sizeof(int))
        + RetainedSize.OfArray(_valueByteOffsets.LongLength, sizeof(int));

    internal int DocumentCount => _documentStarts.Length - 1;
    internal bool HasValues(int documentId)
        => (uint)documentId < (uint)DocumentCount
            && _documentStarts[documentId] < _documentStarts[documentId + 1];

    /// <summary>Returns a document's value count and the flat index of its first value; zero when it has none.</summary>
    internal int GetValueRange(int documentId, out int firstValueIndex)
    {
        if ((uint)documentId >= (uint)DocumentCount)
        {
            firstValueIndex = 0;
            return 0;
        }

        firstValueIndex = _documentStarts[documentId];
        return _documentStarts[documentId + 1] - firstValueIndex;
    }

    internal IReadOnlyList<byte[]> GetValues(int documentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(documentId, DocumentCount);
        int start = _documentStarts[documentId];
        int count = _documentStarts[documentId + 1] - start;
        return count == 0
            ? Array.Empty<byte[]>()
            : new DocValuesSlice<byte[]>(count, index => GetValue(start + index));
    }

    /// <summary>Only for the duration of the containing segment pin.</summary>
    internal ReadOnlySpan<byte> BorrowValue(int index)
    {
        int start = _valueByteOffsets[index];
        long position = checked(_payloadOffset + start);
        return _input.BorrowSpan(_valueByteOffsets[index + 1] - start, ref position);
    }

    /// <summary>Reads the bytes of all values at once. <see cref="CopyValues"/> takes the values from them.</summary>
    internal byte[] ReadAllBytes() => _input.ReadBytesAt(_payloadOffset, _valueByteOffsets[^1]);

    /// <summary>Copies the values of a document to where merging collects them.</summary>
    internal void CopyValues(int documentId, byte[] allBytes, MultiValueColumn<ReadOnlyMemory<byte>> target, int targetDocumentId)
    {
        int start = _documentStarts[documentId];
        var values = target.Add(targetDocumentId, _documentStarts[documentId + 1] - start);
        for (int i = 0; i < values.Length; i++)
            values[i] = allBytes.AsMemory(_valueByteOffsets[start + i].._valueByteOffsets[start + i + 1]);
    }

    /// <summary>
    /// Copies one value into <paramref name="destination"/> when it fits, and returns its length
    /// either way. Nothing is copied when the value is longer than the buffer.
    /// </summary>
    internal int CopyValue(int valueIndex, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(valueIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(valueIndex, _valueByteOffsets.Length - 1);
        int start = _valueByteOffsets[valueIndex];
        int length = _valueByteOffsets[valueIndex + 1] - start;
        if (length <= destination.Length)
            _input.ReadBytesAt(checked(_payloadOffset + start), destination[..length]);
        return length;
    }

    internal byte[] GetValue(int valueIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(valueIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(valueIndex, _valueByteOffsets.Length - 1);
        int start = _valueByteOffsets[valueIndex];
        int length = _valueByteOffsets[valueIndex + 1] - start;
        return _input.ReadBytesAt(checked(_payloadOffset + start), length);
    }

    internal bool HasValuesForEveryDocument()
    {
        for (int documentId = 0; documentId < DocumentCount; documentId++)
        {
            if (_documentStarts[documentId] == _documentStarts[documentId + 1])
                return false;
        }

        return true;
    }

    internal byte[][][] Materialise()
    {
        var values = new byte[DocumentCount][][];
        for (int documentId = 0; documentId < values.Length; documentId++)
            values[documentId] = GetValues(documentId).ToArray();
        return values;
    }
}

/// <summary>Read-only list view used for one document's values without retaining a row array.</summary>
internal sealed class DocValuesSlice<T> : IReadOnlyList<T>
{
    private readonly Func<int, T> _getValue;

    internal DocValuesSlice(int count, Func<int, T> getValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        _getValue = getValue ?? throw new ArgumentNullException(nameof(getValue));
        Count = count;
    }

    public int Count { get; }

    public T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            return _getValue(index);
        }
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (int index = 0; index < Count; index++)
            yield return this[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
