using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// DocValues and numeric index-related methods for SegmentReaderState.
/// </summary>
internal sealed partial class SegmentReaderState
{
    private Dictionary<string, NumericDocValuesColumn> EnsureNumericDocValueColumns()
        => EnsureDocValuesColumns(ref _numericDocValueColumns, ".dvn", NumericDocValuesReader.OpenColumns);

    /// <summary>Materialises the compatibility array only when a caller explicitly requests it.</summary>
    private Dictionary<string, double[]> EnsureNumericDocValues()
    {
        var columns = EnsureNumericDocValueColumns();
        if (_numericDocValues is not null)
            return _numericDocValues;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            if (_numericDocValues is not null)
                return _numericDocValues;
            _numericDocValues = MaterialiseColumns(columns, static column => column.Materialise());
            _numericDocValuesPresence = columns.ToDictionary(
                static entry => entry.Key,
                static entry => entry.Value.Presence,
                StringComparer.Ordinal);
            return _numericDocValues;
        }
    }

    private Dictionary<string, Int64DocValuesColumn> EnsureInt64DocValueColumns()
        => EnsureDocValuesColumns(ref _int64DocValueColumns, ".dvnl", Int64DocValuesReader.OpenColumns);

    /// <summary>Materialises the compatibility array only when a caller explicitly requests it.</summary>
    private Dictionary<string, long[]> EnsureInt64DocValues()
    {
        var columns = EnsureInt64DocValueColumns();
        if (_int64DocValues is not null)
            return _int64DocValues;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            if (_int64DocValues is not null)
                return _int64DocValues;
            _int64DocValues = MaterialiseColumns(columns, static column => column.Materialise());
            _int64DocValuesPresence = columns.ToDictionary(
                static entry => entry.Key,
                static entry => entry.Value.Presence,
                StringComparer.Ordinal);
            return _int64DocValues;
        }
    }

    private Dictionary<string, Int64SortedNumericDocValuesColumn> EnsureInt64SortedDocValueColumns()
        => EnsureDocValuesColumns(ref _int64SortedDocValueColumns, ".dsnl", Int64SortedNumericDocValuesReader.OpenColumns);

    private Dictionary<string, long[][]> EnsureInt64SortedDocValues()
    {
        var columns = EnsureInt64SortedDocValueColumns();
        if (_int64SortedDocValues is not null)
            return _int64SortedDocValues;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            _int64SortedDocValues ??= MaterialiseColumns(columns, static column => column.Materialise());
            return _int64SortedDocValues;
        }
    }

    private Dictionary<string, SortedDocValuesColumn> EnsureSortedDocValueColumns()
        => EnsureDocValuesColumns(ref _sortedDocValueColumns, ".dvs", SortedDocValuesReader.OpenColumns);

    /// <summary>Materialises the compatibility array only when a caller explicitly requests it.</summary>
    private Dictionary<string, string[]> EnsureSortedDocValues()
    {
        var columns = EnsureSortedDocValueColumns();
        if (_sortedDocValues is not null)
            return _sortedDocValues;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            if (_sortedDocValues is not null)
                return _sortedDocValues;
            _sortedDocValues = MaterialiseColumns(columns, static column => column.Materialise());
            _sortedDocValuesPresence = columns.ToDictionary(
                static entry => entry.Key,
                static entry => entry.Value.Presence,
                StringComparer.Ordinal);
            return _sortedDocValues;
        }
    }

    private Dictionary<string, SortedSetDocValuesColumn> EnsureSortedSetDocValueColumns()
        => EnsureDocValuesColumns(ref _sortedSetDocValueColumns, ".dss", SortedSetDocValuesReader.OpenColumns);

    private Dictionary<string, string[][]> EnsureSortedSetDocValues()
    {
        var columns = EnsureSortedSetDocValueColumns();
        if (_sortedSetDocValues is not null)
            return _sortedSetDocValues;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            _sortedSetDocValues ??= MaterialiseColumns(columns, static column => column.Materialise());
            return _sortedSetDocValues;
        }
    }

    private Dictionary<string, string[]> EnsureSortedDocValueTerms()
    {
        if (_sortedDocValueTerms is not null)
            return _sortedDocValueTerms;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            _sortedDocValueTerms ??= EnsureSortedDocValueColumns().ToDictionary(
                static entry => entry.Key,
                static entry => entry.Value.CopyTerms(),
                StringComparer.Ordinal);
            return _sortedDocValueTerms;
        }
    }

    private Dictionary<string, string[]> EnsureSortedSetDocValueTerms()
    {
        if (_sortedSetDocValueTerms is not null)
            return _sortedSetDocValueTerms;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            _sortedSetDocValueTerms ??= EnsureSortedSetDocValueColumns().ToDictionary(
                static entry => entry.Key,
                static entry => entry.Value.CopyTerms(),
                StringComparer.Ordinal);
            return _sortedSetDocValueTerms;
        }
    }

    private Dictionary<string, SortedNumericDocValuesColumn> EnsureSortedNumericDocValueColumns()
        => EnsureDocValuesColumns(ref _sortedNumericDocValueColumns, ".dsn", SortedNumericDocValuesReader.OpenColumns);

    private Dictionary<string, double[][]> EnsureSortedNumericDocValues()
    {
        var columns = EnsureSortedNumericDocValueColumns();
        if (_sortedNumericDocValues is not null)
            return _sortedNumericDocValues;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            _sortedNumericDocValues ??= MaterialiseColumns(columns, static column => column.Materialise());
            return _sortedNumericDocValues;
        }
    }

    private Dictionary<string, BinaryDocValuesColumn> EnsureBinaryDocValueColumns()
        => EnsureDocValuesColumns(ref _binaryDocValueColumns, ".dvb", BinaryDocValuesReader.OpenColumns);

    private Dictionary<string, byte[][][]> EnsureBinaryDocValues()
    {
        var columns = EnsureBinaryDocValueColumns();
        if (_binaryDocValues is not null)
            return _binaryDocValues;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            _binaryDocValues ??= MaterialiseColumns(columns, static column => column.Materialise());
            return _binaryDocValues;
        }
    }

    private Dictionary<string, TColumn> EnsureDocValuesColumns<TColumn>(
        ref Dictionary<string, TColumn>? columns,
        string extension,
        Func<IndexInput, int?, Dictionary<string, TColumn>> open)
    {
        if (columns is not null)
            return columns;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            if (columns is not null)
                return columns;
            if (!_files.Exists(extension))
                return columns = new Dictionary<string, TColumn>(StringComparer.Ordinal);

            IndexInput input = _files.OpenInput(extension);
            try
            {
                Dictionary<string, TColumn> opened = open(input, _info.DocCount);
                _docValuesInputs.Add(input);
                return columns = opened;
            }
            catch
            {
                input.Dispose();
                throw;
            }
        }
    }

    private static Dictionary<string, TValue> MaterialiseColumns<TColumn, TValue>(
        Dictionary<string, TColumn> columns,
        Func<TColumn, TValue> materialise)
    {
        var values = new Dictionary<string, TValue>(columns.Count, StringComparer.Ordinal);
        foreach ((string field, TColumn column) in columns)
            values.Add(field, materialise(column));
        return values;
    }

    /// <summary>Tries to get one numeric value, falling back to the packed DocValues column.</summary>
    public bool TryGetNumericValue(string field, int docId, out double value)
    {
        value = 0;
        var numericIndex = EnsureNumericIndex();
        if (numericIndex.TryGetValue(field, out var fieldMap))
            return fieldMap.TryGetValue(docId, out value);

        return EnsureNumericDocValueColumns().TryGetValue(field, out var column)
            && column.TryGetValue(docId, out value);
    }

    /// <summary>Gets the packed numeric DocValues column for a caller holding a segment lease.</summary>
    internal bool TryGetNumericDocValues(
        string field,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NumericDocValuesColumn? values)
        => EnsureNumericDocValueColumns().TryGetValue(field, out values);

    /// <summary>Tries to get one Int64 value, falling back to the packed DocValues column.</summary>
    public bool TryGetInt64Value(string field, int docId, out long value)
    {
        value = 0;
        var int64Index = EnsureInt64Index();
        if (int64Index.TryGetValue(field, out var fieldMap))
            return fieldMap.TryGetValue(docId, out value);

        return EnsureInt64DocValueColumns().TryGetValue(field, out var column)
            && column.TryGetValue(docId, out value);
    }

    public bool TryGetSortedDocValue(string field, int docId, out string value)
    {
        value = string.Empty;
        if (!EnsureSortedDocValueColumns().TryGetValue(field, out var column)
            || !column.TryGetOrdinal(docId, out _))
            return false;

        value = column.ValueCount == 0 ? string.Empty : column.GetValue(docId);
        return true;
    }

    public bool TryGetSortedDocOrdinal(string field, int docId, out int ordinal)
    {
        ordinal = -1;
        if (!EnsureSortedDocValueColumns().TryGetValue(field, out var column)
            || column.ValueCount == 0)
            return false;
        return column.TryGetOrdinal(docId, out ordinal);
    }

    internal DocValuesView<string> GetSortedSetView(string field, int docId)
        => EnsureSortedSetDocValueColumns().TryGetValue(field, out var column)
            ? new DocValuesView<string>(column, docId)
            : default;

    public bool TryGetSortedSetDocValues(string field, int docId, out IReadOnlyList<string> values)
    {
        if (!EnsureSortedSetDocValueColumns().TryGetValue(field, out var column)
            || !column.HasValues(docId))
        {
            values = Array.Empty<string>();
            return false;
        }

        values = column.GetValues(docId);
        return true;
    }

    /// <summary>Reads a document's sorted-set ordinals without copying, for a caller holding a lease or pin.</summary>
    internal bool TryGetSortedSetDocOrdinalSpan(string field, int docId, out ReadOnlySpan<int> ordinals)
    {
        if (!EnsureSortedSetDocValueColumns().TryGetValue(field, out var column))
        {
            ordinals = [];
            return false;
        }

        ordinals = column.GetOrdinalSpan(docId);
        return !ordinals.IsEmpty;
    }

    /// <summary>Gets the first or last of a document's sorted-set values without copying the others.</summary>
    internal bool TryGetSortedSetBoundaryValue(string field, int docId, bool last, out string value)
    {
        value = string.Empty;
        if (!EnsureSortedSetDocValueColumns().TryGetValue(field, out var column) || !column.HasValues(docId))
            return false;
        value = column.GetBoundaryValue(docId, last);
        return true;
    }

    /// <summary>
    /// Whether an index sort from before 4.3 placed every document by the value that a search sorts it by. It used the
    /// last of several text values, and ignored a value without doc values when the field has some.
    /// </summary>
    internal bool IsOrderedAsSearched(Search.Scoring.SortField sort)
    {
        string field = sort.FieldName;
        switch (sort.Type)
        {
            case Search.Scoring.SortFieldType.Numeric:
                if (!OrdersWholeNumbersAsSearched(sort))
                    return false;
                if (!EnsureSortedNumericDocValueColumns().TryGetValue(field, out var numbers))
                    return !HasNumericDocValues(field);
                return numbers.DocumentsWithValues == numbers.DocumentCount
                    || (EnsureNumericIndex().TryGetValue(field, out var indexedNumbers) && indexedNumbers.Count == numbers.DocumentsWithValues);
            case Search.Scoring.SortFieldType.Int64:
                if (!EnsureInt64SortedDocValueColumns().TryGetValue(field, out var integers))
                    return !HasInt64DocValues(field);
                return integers.DocumentsWithValues == integers.DocumentCount
                    || (EnsureInt64Index().TryGetValue(field, out var indexedIntegers) && indexedIntegers.Count == integers.DocumentsWithValues);
            case Search.Scoring.SortFieldType.String:
                return !EnsureSortedDocValueColumns().TryGetValue(field, out var texts)
                    || (texts.Presence is null
                        && (!EnsureSortedSetDocValueColumns().TryGetValue(field, out var several) || !several.HasRepeatedValues));
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether the segment's own index sort, by decimals, placed a field of whole numbers by the values that a search
    /// sorts it by. Before 4.4 only their stored copies counted. Read once for each reader.
    /// </summary>
    internal bool OrdersWholeNumbersAsSearched(Search.Scoring.SortField sort)
    {
        string field = sort.FieldName;
        if (!HasInt64DocValues(field) && !HasSortedInt64DocValues(field) && !HasInt64Index(field))
            return true;
        if (_ordersWholeNumbersAsSearched is { } known)
            return known;

        bool ordered = true;
        double previous = 0;
        for (int docId = 0; docId < MaxDoc && ordered; docId++)
        {
            // A document without a value here can still have a stored one, so its place is not known.
            ordered = TryGetNumericSortValue(field, docId, sort.Selector, out double value);
            int comparison = docId == 0 ? 0 : previous.CompareTo(value);
            ordered &= sort.Descending ? comparison >= 0 : comparison <= 0;
            previous = value;
        }

        _ordersWholeNumbersAsSearched = ordered;
        return ordered;
    }

    private bool? _ordersWholeNumbersAsSearched;

    /// <summary>Gets the decimal to sort a document by from its columns. Whole numbers have columns of their own.</summary>
    internal bool TryGetNumericSortValue(string field, int docId, Search.Scoring.SortValueSelector selector, out double value)
    {
        // Single-valued fields are the common case: read the value in place instead of copying a slice.
        if (TryGetSingleSortedNumericValue(field, docId, out value, out bool multiValued))
            return true;
        if (multiValued && GetSortedNumericView(field, docId) is { Count: > 0 } values)
        {
            value = selector == Search.Scoring.SortValueSelector.Max ? values[^1] : values[0];
            return true;
        }
        if (TryGetNumericValue(field, docId, out value))
            return true;
        bool found = TryGetInt64SortValue(field, docId, selector, out long whole);
        value = whole;
        return found;
    }

    /// <summary>Gets the whole number to sort a document by from its columns.</summary>
    internal bool TryGetInt64SortValue(string field, int docId, Search.Scoring.SortValueSelector selector, out long value)
    {
        if (TryGetSingleSortedInt64Value(field, docId, out value, out bool multiValued))
            return true;
        if (multiValued && GetSortedInt64View(field, docId) is { Count: > 0 } values)
        {
            value = selector == Search.Scoring.SortValueSelector.Max ? values[^1] : values[0];
            return true;
        }
        return TryGetInt64Value(field, docId, out value);
    }

    /// <summary>Whether a document has NaN beside another number in a repeated field.</summary>
    internal bool HasNaNAmongRepeatedNumbers(string field)
        => EnsureSortedNumericDocValueColumns().TryGetValue(field, out var column) && column.HasNaNAmongRepeatedValues();

    /// <summary>Whether the segment has both string columns, and a document with a value in the single-value one only.</summary>
    internal bool HasSingleValuesOutsideSet(string field)
        => EnsureSortedSetDocValueColumns().TryGetValue(field, out var set)
            && EnsureSortedDocValueColumns().TryGetValue(field, out var single)
            && set.LacksValuesOf(single);

    public bool TryGetSortedSetDocOrdinals(string field, int docId, out IReadOnlyList<int> ordinals)
    {
        if (!EnsureSortedSetDocValueColumns().TryGetValue(field, out var column)
            || !column.HasValues(docId))
        {
            ordinals = Array.Empty<int>();
            return false;
        }

        ordinals = column.GetOrdinals(docId);
        return true;
    }

    internal DocValuesView<double> GetSortedNumericView(string field, int docId)
        => EnsureSortedNumericDocValueColumns().TryGetValue(field, out var column)
            ? new DocValuesView<double>(column, docId)
            : default;

    public bool TryGetSortedNumericDocValues(string field, int docId, out IReadOnlyList<double> values)
    {
        if (!EnsureSortedNumericDocValueColumns().TryGetValue(field, out var column)
            || !column.HasValues(docId))
        {
            values = Array.Empty<double>();
            return false;
        }

        values = column.GetValues(docId);
        return true;
    }

    internal DocValuesView<long> GetSortedInt64View(string field, int docId)
        => EnsureInt64SortedDocValueColumns().TryGetValue(field, out var column)
            ? new DocValuesView<long>(column, docId)
            : default;

    public bool TryGetSortedInt64DocValues(string field, int docId, out IReadOnlyList<long> values)
    {
        if (!EnsureInt64SortedDocValueColumns().TryGetValue(field, out var column)
            || !column.HasValues(docId))
        {
            values = Array.Empty<long>();
            return false;
        }

        values = column.GetValues(docId);
        return true;
    }

    /// <summary>
    /// Reads a document's only sorted-numeric value without materialising a slice. Returns
    /// <see langword="false"/> with <paramref name="multiValued"/> set when it has more than one.
    /// </summary>
    internal bool TryGetSingleSortedNumericValue(string field, int docId, out double value, out bool multiValued)
    {
        value = 0;
        multiValued = false;
        if (!EnsureSortedNumericDocValueColumns().TryGetValue(field, out var column))
            return false;
        int count = column.GetValueRange(docId, out int firstValueIndex);
        if (count != 1)
        {
            multiValued = count > 1;
            return false;
        }

        value = column.GetFlatValue(firstValueIndex);
        return true;
    }

    /// <summary>The Int64 form of <see cref="TryGetSingleSortedNumericValue"/>.</summary>
    internal bool TryGetSingleSortedInt64Value(string field, int docId, out long value, out bool multiValued)
    {
        value = 0;
        multiValued = false;
        if (!EnsureInt64SortedDocValueColumns().TryGetValue(field, out var column))
            return false;
        int count = column.GetValueRange(docId, out int firstValueIndex);
        if (count != 1)
        {
            multiValued = count > 1;
            return false;
        }

        value = column.GetFlatValue(firstValueIndex);
        return true;
    }

    /// <summary>Gets the binary DocValues column for a caller holding a segment lease or query pin.</summary>
    internal bool TryGetBinaryDocValuesColumn(
        string field,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryDocValuesColumn? column)
        => EnsureBinaryDocValueColumns().TryGetValue(field, out column);

    public bool TryGetBinaryDocValues(string field, int docId, out IReadOnlyList<byte[]> values)
    {
        if (!EnsureBinaryDocValueColumns().TryGetValue(field, out var column)
            || !column.HasValues(docId))
        {
            values = Array.Empty<byte[]>();
            return false;
        }

        values = column.GetValues(docId);
        return true;
    }

    internal bool HasNumericDocValues(string field) => EnsureNumericDocValueColumns().ContainsKey(field);
    internal bool HasInt64DocValues(string field) => EnsureInt64DocValueColumns().ContainsKey(field);
    internal bool HasSortedDocValues(string field) => EnsureSortedDocValueColumns().ContainsKey(field);
    internal bool HasSortedSetDocValues(string field) => EnsureSortedSetDocValueColumns().ContainsKey(field);
    internal bool HasSortedNumericDocValues(string field) => EnsureSortedNumericDocValueColumns().ContainsKey(field);
    internal bool HasSortedInt64DocValues(string field) => EnsureInt64SortedDocValueColumns().ContainsKey(field);
    internal bool HasBinaryDocValues(string field) => EnsureBinaryDocValueColumns().ContainsKey(field);

    internal bool HasBinaryDocValue(string field, int docId)
        => EnsureBinaryDocValueColumns().TryGetValue(field, out var column)
            && column.HasValues(docId);

    internal void ValidateDocValuesDocumentCounts()
    {
        int expectedDocumentCount = _info.DocCount;
        ValidateColumnDocumentCounts(EnsureNumericDocValueColumns(), expectedDocumentCount);
        ValidateColumnDocumentCounts(EnsureInt64DocValueColumns(), expectedDocumentCount);
        ValidateColumnDocumentCounts(EnsureSortedDocValueColumns(), expectedDocumentCount);
        ValidateColumnDocumentCounts(EnsureSortedSetDocValueColumns(), expectedDocumentCount);
        ValidateColumnDocumentCounts(EnsureSortedNumericDocValueColumns(), expectedDocumentCount);
        ValidateColumnDocumentCounts(EnsureInt64SortedDocValueColumns(), expectedDocumentCount);
        ValidateColumnDocumentCounts(EnsureBinaryDocValueColumns(), expectedDocumentCount);
    }

    private static void ValidateColumnDocumentCounts<TColumn>(
        Dictionary<string, TColumn> columns,
        int expectedDocumentCount)
    {
        foreach ((string field, TColumn column) in columns)
        {
            int documentCount = column switch
            {
                NumericDocValuesColumn numeric => numeric.DocumentCount,
                Int64DocValuesColumn int64 => int64.DocumentCount,
                SortedDocValuesColumn sorted => sorted.DocumentCount,
                SortedSetDocValuesColumn sortedSet => sortedSet.DocumentCount,
                SortedNumericDocValuesColumn sortedNumeric => sortedNumeric.DocumentCount,
                Int64SortedNumericDocValuesColumn int64SortedNumeric => int64SortedNumeric.DocumentCount,
                BinaryDocValuesColumn binary => binary.DocumentCount,
                _ => throw new InvalidOperationException($"Unsupported DocValues column type '{typeof(TColumn)}'."),
            };

            if (documentCount != expectedDocumentCount)
                throw new InvalidDataException(
                    $"DocValues field '{field}' contains {documentCount} documents but the segment declares {expectedDocumentCount}.");
        }
    }

    /// <summary>Returns whether a binary DocValues field has at least one value for every segment document.</summary>
    internal bool HasBinaryDocValuesForEveryDocument(string field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!EnsureBinaryDocValueColumns().TryGetValue(field, out var column)
            || column.DocumentCount != _info.DocCount)
            return false;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            _binaryDocValuesFullCoverage ??= new Dictionary<string, bool>(StringComparer.Ordinal);
            if (_binaryDocValuesFullCoverage.TryGetValue(field, out bool hasFullCoverage))
                return hasFullCoverage;

            hasFullCoverage = column.HasValuesForEveryDocument();
            _binaryDocValuesFullCoverage.Add(field, hasFullCoverage);
            return hasFullCoverage;
        }
    }

    /// <summary>Returns the NumericDocValues array for a field, or null if unavailable.</summary>
    public double[]? GetNumericDocValues(string field)
        => EnsureNumericDocValues().GetValueOrDefault(field);

    /// <summary>Returns the SortedDocValues array for a field, or null if unavailable.</summary>
    public string[]? GetSortedDocValues(string field)
        => EnsureSortedDocValues().GetValueOrDefault(field);

    /// <summary>Returns the SortedSetDocValues array for a field, or null if unavailable.</summary>
    public string[][]? GetSortedSetDocValues(string field)
        => EnsureSortedSetDocValues().GetValueOrDefault(field);

    /// <summary>Returns the sorted local term dictionary for a field, or null if unavailable.</summary>
    public string[]? GetSortedDocValueTerms(string field)
        => EnsureSortedDocValueTerms().GetValueOrDefault(field);

    internal IReadOnlyList<string>? GetSortedDocValueTermsView(string field)
    {
        var terms = GetSortedDocValueTerms(field);
        return terms is null ? null : Array.AsReadOnly(terms);
    }

    /// <summary>Returns the sorted-set local term dictionary for a field, or null if unavailable.</summary>
    public string[]? GetSortedSetDocValueTerms(string field)
        => EnsureSortedSetDocValueTerms().GetValueOrDefault(field);

    internal IReadOnlyList<string>? GetSortedSetDocValueTermsView(string field)
    {
        var terms = GetSortedSetDocValueTerms(field);
        return terms is null ? null : Array.AsReadOnly(terms);
    }

    /// <summary>Returns the SortedNumericDocValues array for a field, or null if unavailable.</summary>
    public double[][]? GetSortedNumericDocValues(string field)
        => EnsureSortedNumericDocValues().GetValueOrDefault(field);

    /// <summary>Returns the BinaryDocValues array for a field, or null if unavailable.</summary>
    public byte[][][]? GetBinaryDocValues(string field)
        => EnsureBinaryDocValues().GetValueOrDefault(field);

    /// <summary>Returns the Int64DocValues array for a field, or null if unavailable.</summary>
    public long[]? GetInt64DocValues(string field)
        => EnsureInt64DocValues().GetValueOrDefault(field);

    /// <summary>Returns the Int64SortedNumericDocValues array for a field, or null if unavailable.</summary>
    public long[][]? GetSortedInt64DocValues(string field)
        => EnsureInt64SortedDocValues().GetValueOrDefault(field);
}
