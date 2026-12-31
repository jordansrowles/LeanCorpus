namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>
/// Collects the values of a field that can have several for each document. All of them are in one array, because an array
/// for each document costs most of the time of writing the column.
/// </summary>
internal sealed class MultiValueColumn<T>(int documentCount)
{
    private readonly int[] _starts = new int[documentCount];
    private readonly int[] _counts = new int[documentCount];
    private T[] _values = [];

    internal int DocumentCount => documentCount;

    /// <summary>Gets the number of values of all documents.</summary>
    internal int ValueCount { get; private set; }

    /// <summary>Gets the values of a document.</summary>
    internal ReadOnlySpan<T> this[int documentId] => _values.AsSpan(_starts[documentId], _counts[documentId]);

    /// <summary>
    /// Makes room for the values of a document, which has none yet, and returns it to be filled. Documents can come in any
    /// order.
    /// </summary>
    internal Span<T> Add(int documentId, int count)
    {
        int needed = checked(ValueCount + count);
        if (needed > _values.Length)
            Array.Resize(ref _values, (int)Math.Clamp(Math.Max(needed, _values.Length * 2L), 16, Array.MaxLength));
        _starts[documentId] = ValueCount;
        _counts[documentId] = count;
        ValueCount = needed;
        return _values.AsSpan(_starts[documentId], count);
    }

    /// <summary>Copies the values from a list for each document. Documents beyond the lists have none.</summary>
    internal static MultiValueColumn<T> From(IReadOnlyList<T>?[] values, int documentCount)
        => From(values, documentCount, static value => value);

    /// <inheritdoc cref="From(IReadOnlyList{T}[], int)"/>
    internal static MultiValueColumn<T> From<TSource>(IReadOnlyList<TSource>?[] values, int documentCount, Func<TSource, T> convert)
    {
        var column = new MultiValueColumn<T>(documentCount);
        for (int documentId = 0; documentId < Math.Min(values.Length, documentCount); documentId++)
        {
            if (values[documentId] is not { Count: > 0 } source)
                continue;
            var target = column.Add(documentId, source.Count);
            for (int i = 0; i < target.Length; i++)
                target[i] = convert(source[i]);
        }

        return column;
    }

    /// <summary>
    /// The values of all documents in order, each document's sorted, and where each document starts. The last start is the
    /// number of values.
    /// </summary>
    internal (int[] Starts, T[] Values) Flatten(bool sort)
    {
        var starts = new int[documentCount + 1];
        var values = new T[ValueCount];
        int next = 0;
        for (int documentId = 0; documentId < documentCount; documentId++)
        {
            starts[documentId] = next;
            var target = values.AsSpan(next, _counts[documentId]);
            this[documentId].CopyTo(target);
            // Sorting can move equal numbers with different bits, such as 0 and -0, so a sorted document stays as it is.
            if (sort && !IsSorted(target))
                target.Sort();
            next += target.Length;
        }

        starts[documentCount] = next;
        return (starts, values);
    }

    private static bool IsSorted(ReadOnlySpan<T> values)
    {
        for (int i = 1; i < values.Length; i++)
        {
            if (Comparer<T>.Default.Compare(values[i - 1], values[i]) > 0)
                return false;
        }

        return true;
    }
}
