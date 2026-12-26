using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Util;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// DocValues and numeric index-related methods for SegmentReaderState.
/// </summary>
internal sealed partial class SegmentReaderState
{
    /// <summary>Lazy-loads the numeric index (.num) for range queries.</summary>
    /// <remarks>
    /// The built index is returned without allocating; only the first call creates the
    /// capturing factory that loads it.
    /// </remarks>
    private Dictionary<string, Dictionary<int, double>> EnsureNumericIndex()
        => Volatile.Read(ref _numericIndex) ?? LoadNumericIndex();

    private Dictionary<string, Dictionary<int, double>> LoadNumericIndex()
    {
        return LazyInitializer.EnsureInitialized(ref _numericIndex, ref _lazyInitLock, () =>
        {
            return _files.Exists(".num")
                ? ReadNumericIndex(_files.OpenInput(".num"))
                : new Dictionary<string, Dictionary<int, double>>();
        })!;
    }

    private Dictionary<string, NumericDocValuesColumn> EnsureNumericDocValueColumns()
        => EnsureDocValuesColumns(ref _numericDocValueColumns, ".dvn", NumericDocValuesReader.OpenColumns);

    /// <summary>Lazy-loads the 64-bit integer index (.numl) for range queries.</summary>
    /// <remarks>As <see cref="EnsureNumericIndex"/>, the built index is returned without allocating.</remarks>
    private Dictionary<string, Dictionary<int, long>> EnsureInt64Index()
        => Volatile.Read(ref _int64Index) ?? LoadInt64Index();

    private Dictionary<string, Dictionary<int, long>> LoadInt64Index()
    {
        return LazyInitializer.EnsureInitialized(ref _int64Index, ref _lazyInitLock, () =>
        {
            return _files.Exists(".numl")
                ? ReadInt64Index(_files.OpenInput(".numl"))
                : new Dictionary<string, Dictionary<int, long>>();
        })!;
    }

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
        if (multiValued && TryGetSortedNumericDocValues(field, docId, out var values) && values.Count > 0)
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
        if (multiValued && TryGetSortedInt64DocValues(field, docId, out var values) && values.Count > 0)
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

    /// <summary>
    /// Returns <see langword="true"/> when a numeric field with the given name exists
    /// in this segment, regardless of which documents have values for it.
    /// Checks the sparse numeric index (.num), dense numeric doc values (.dvn),
    /// sorted-numeric doc values (.dsn), and the 64-bit integer equivalents.
    /// </summary>
    public bool HasNumericField(string field)
    {
        if (EnsureNumericIndex().ContainsKey(field))
            return true;
        if (HasNumericDocValues(field))
            return true;
        if (HasSortedNumericDocValues(field))
            return true;
        if (EnsureInt64Index().ContainsKey(field))
            return true;
        if (HasInt64DocValues(field))
            return true;
        if (HasSortedInt64DocValues(field))
            return true;
        return false;
    }

    /// <summary>Returns whether a sparse double numeric index contains a field.</summary>
    internal bool HasNumericIndex(string field) => EnsureNumericIndex().ContainsKey(field);

    /// <summary>Returns whether a sparse Int64 numeric index contains a field.</summary>
    internal bool HasInt64Index(string field) => EnsureInt64Index().ContainsKey(field);

    /// <summary>
    /// Returns all document IDs that have a numeric value in the given field within the specified range.
    /// </summary>
    public List<(int DocId, double Value)> GetNumericRange(string field, double min, double max, LiveDocs? liveDocs)
    {
        var results = new List<(int, double)>();
        VisitNumericRange(field, min, max, (docId, value) => results.Add((docId, value)), liveDocs);
        return results;
    }

    internal bool VisitNumericRange(string field, double min, double max, Action<int, double> visitor, LiveDocs? liveDocs)
    {
        ArgumentNullException.ThrowIfNull(visitor);

        var bkd = EnsureBkdReader();
        if (bkd is not null && bkd.HasField(field))
        {
            void Live(int docId, double value)
            {
                if (liveDocs is null || liveDocs.IsLive(docId))
                    visitor(docId, value);
            }

            bkd.VisitRange(field, min, max, Live);
            string companion = NumericPointFields.Companion(field);
            if (bkd.HasField(companion))
                bkd.VisitRange(companion, min, max, Live);
            return true;
        }

        var numericIndex = EnsureNumericIndex();
        if (numericIndex.TryGetValue(field, out var fieldMap))
        {
            foreach (var (docId, value) in fieldMap)
            {
                if (value >= min && value <= max && (liveDocs?.IsLive(docId) ?? true))
                    visitor(docId, value);
            }

            return true;
        }

        var numericDocValues = EnsureNumericDocValueColumns();
        if (!numericDocValues.TryGetValue(field, out var column))
            return false;

        for (int docId = 0; docId < column.DocumentCount; docId++)
        {
            if (liveDocs?.IsLive(docId) == false)
                continue;

            if (!column.TryGetValue(docId, out double value))
                continue;

            if (value >= min && value <= max)
                visitor(docId, value);
        }

        return true;
    }

    /// <summary>
    /// Finds the column that answers a range over <paramref name="field"/> as VisitNumericRange would, one document
    /// at a time. There is none when a document can have several values, or an indexed value that the column lacks.
    /// </summary>
    internal bool TryGetNumericRangeColumn(
        string field, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NumericDocValuesColumn? column)
        => EnsureNumericDocValueColumns().TryGetValue(field, out column)
            && _numericColumnsForRanges.GetOrAdd(field, static (name, self) => self.NumericColumnMatchesPoints(name), this);

    private bool NumericColumnMatchesPoints(string field)
    {
        var bkd = EnsureBkdReader();
        if (bkd is null || !bkd.HasField(field))
            return !EnsureNumericIndex().ContainsKey(field);
        if (bkd.HasField(NumericPointFields.Companion(field)))
            return false;

        // Every document with doc values is also indexed, so equal counts mean the same documents.
        var column = EnsureNumericDocValueColumns()[field];
        if (bkd.CountPoints(field) != column.ValueCount)
            return false;
        if (_info.HasFormatVersions)
            return true;

        // Before companion points, a repeated field kept its last value as the point even when only an earlier one had
        // doc values.
        bool same = true;
        bkd.VisitAll(field, (docId, value) => same &= column.TryGetValue(docId, out var stored) && stored.Equals(value)); // NOSONAR: S1244, the same number was stored twice.
        return same;
    }

    /// <summary>
    /// Finds the column that answers a range over <paramref name="field"/> as VisitInt64Range would, one document
    /// at a time. There is none when a document can have several values, or an indexed value that the column lacks.
    /// </summary>
    internal bool TryGetInt64RangeColumn(
        string field, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Int64DocValuesColumn? column)
        => EnsureInt64DocValueColumns().TryGetValue(field, out column)
            && _int64ColumnsForRanges.GetOrAdd(field, static (name, self) => self.Int64ColumnMatchesPoints(name), this);

    private bool Int64ColumnMatchesPoints(string field)
    {
        var bkd = EnsureInt64BkdReader();
        if (bkd is null || !bkd.HasField(field))
            return !EnsureInt64Index().ContainsKey(field);
        if (bkd.HasField(NumericPointFields.Companion(field)))
            return false;

        // Every document with doc values is also indexed, so equal counts mean the same documents.
        var column = EnsureInt64DocValueColumns()[field];
        if (bkd.CountPoints(field) != column.ValueCount)
            return false;
        if (_info.HasFormatVersions)
            return true;

        // Before companion points, a repeated field kept its last value as the point even when only an earlier one had
        // doc values.
        bool same = true;
        bkd.VisitAll(field, (docId, value) => same &= column.TryGetValue(docId, out var stored) && stored == value);
        return same;
    }

    /// <summary>Estimates how many points a range has, from above. All documents when the field has no point tree.</summary>
    internal long EstimateNumericRange(string field, double min, double max)
        => EnsureBkdReader() is { } bkd && bkd.HasField(field) ? bkd.EstimatePoints(field, min, max) : MaxDoc;

    /// <summary>Estimates how many points a range has, from above. All documents when the field has no point tree.</summary>
    internal long EstimateInt64Range(string field, long min, long max)
        => EnsureInt64BkdReader() is { } bkd && bkd.HasField(field) ? bkd.EstimatePoints(field, min, max) : MaxDoc;

    /// <summary>
    /// Returns all document IDs whose numeric point value is equal to any value in the supplied set.
    /// </summary>
    public List<(int DocId, double Value)> GetNumericPointsInSet(string field, IReadOnlySet<double> values, LiveDocs? liveDocs)
    {
        ArgumentNullException.ThrowIfNull(values);

        var results = new List<(int, double)>();
        if (values.Count == 0)
            return results;

        var bkd = EnsureBkdReader();
        if (bkd is not null && bkd.HasField(field))
        {
            try
            {
                var raw = bkd.ExactSetQuery(field, values);
                string companion = NumericPointFields.Companion(field);
                if (bkd.HasField(companion))
                    raw = OncePerDocument(raw, bkd.ExactSetQuery(companion, values));
                if (liveDocs is null)
                    return raw;

                results.Capacity = raw.Count;
                foreach (var hit in raw)
                {
                    if (liveDocs.IsLive(hit.DocId))
                        results.Add(hit);
                }
                return results;
            }
            catch (EndOfStreamException)
            {
                // BKD file is corrupt or truncated; fall back to numeric index.
            }
        }

        var numericIndex = EnsureNumericIndex();
        if (!numericIndex.TryGetValue(field, out var fieldMap))
            return results;

        foreach (var (docId, value) in fieldMap)
        {
            if (values.Contains(value) && (liveDocs?.IsLive(docId) ?? true))
                results.Add((docId, value));
        }

        return results;
    }

    /// <summary>
    /// Returns all document IDs that have a 64-bit integer value in the given field within the specified range.
    /// </summary>
    public List<(int DocId, long Value)> GetInt64Range(string field, long min, long max, LiveDocs? liveDocs)
    {
        var results = new List<(int, long)>();
        VisitInt64Range(field, min, max, (docId, value) => results.Add((docId, value)), liveDocs);
        return results;
    }

    internal bool VisitInt64Range(string field, long min, long max, Action<int, long> visitor, LiveDocs? liveDocs)
    {
        ArgumentNullException.ThrowIfNull(visitor);

        var bkd = EnsureInt64BkdReader();
        if (bkd is not null && bkd.HasField(field))
        {
            void Live(int docId, long value)
            {
                if (liveDocs is null || liveDocs.IsLive(docId))
                    visitor(docId, value);
            }

            bkd.VisitRange(field, min, max, Live);
            string companion = NumericPointFields.Companion(field);
            if (bkd.HasField(companion))
                bkd.VisitRange(companion, min, max, Live);
            return true;
        }

        var int64Index = EnsureInt64Index();
        if (int64Index.TryGetValue(field, out var fieldMap))
        {
            foreach (var (docId, value) in fieldMap)
            {
                if (value >= min && value <= max && (liveDocs?.IsLive(docId) ?? true))
                    visitor(docId, value);
            }

            return true;
        }

        var int64DocValues = EnsureInt64DocValueColumns();
        if (!int64DocValues.TryGetValue(field, out var column))
            return false;

        for (int docId = 0; docId < column.DocumentCount; docId++)
        {
            if (liveDocs?.IsLive(docId) == false)
                continue;

            if (!column.TryGetValue(docId, out long value))
                continue;

            if (value >= min && value <= max)
                visitor(docId, value);
        }

        return true;
    }

    /// <summary>
    /// Returns all document IDs whose 64-bit integer point value is equal to any value in the supplied set.
    /// </summary>
    public List<(int DocId, long Value)> GetInt64PointsInSet(string field, IReadOnlySet<long> values, LiveDocs? liveDocs)
    {
        ArgumentNullException.ThrowIfNull(values);

        var results = new List<(int, long)>();
        if (values.Count == 0)
            return results;

        var bkd = EnsureInt64BkdReader();
        if (bkd is not null && bkd.HasField(field))
        {
            try
            {
                var raw = bkd.ExactSetQuery(field, values);
                string companion = NumericPointFields.Companion(field);
                if (bkd.HasField(companion))
                    raw = OncePerDocument(raw, bkd.ExactSetQuery(companion, values));
                if (liveDocs is null)
                    return raw;

                results.Capacity = raw.Count;
                foreach (var hit in raw)
                {
                    if (liveDocs.IsLive(hit.DocId))
                        results.Add(hit);
                }
                return results;
            }
            catch (EndOfStreamException)
            {
                // BKD file is corrupt or truncated; fall back to the numeric index.
            }
        }

        var int64Index = EnsureInt64Index();
        if (!int64Index.TryGetValue(field, out var fieldMap))
            return results;

        foreach (var (docId, value) in fieldMap)
        {
            if (values.Contains(value) && (liveDocs?.IsLive(docId) ?? true))
                results.Add((docId, value));
        }

        return results;
    }

    /// <summary>
    /// Whether the segment holds earlier values of a repeated numeric field as companion points (ADR065). Range
    /// visits can then return one document more than once, once per matching value.
    /// </summary>
    internal bool HasNumericCompanionPoints(string field) =>
        EnsureBkdReader()?.HasField(NumericPointFields.Companion(field)) == true;

    /// <inheritdoc cref="HasNumericCompanionPoints"/>
    internal bool HasInt64CompanionPoints(string field) =>
        EnsureInt64BkdReader()?.HasField(NumericPointFields.Companion(field)) == true;

    /// <summary>
    /// Visits every companion point of <paramref name="field"/>, live or not. Used by merges, so points that cannot be
    /// read are an error here: they may be the only copy of a value, and the merge would drop them for good.
    /// </summary>
    internal void VisitNumericCompanionPoints(string field, Action<int, double> visitor)
    {
        var bkd = EnsureBkdReader();
        RequireCompanionPoints(".bkd", _bkdFailure);
        string companion = NumericPointFields.Companion(field);
        if (bkd is not null && bkd.HasField(companion))
            bkd.VisitAll(companion, visitor);
    }

    /// <inheritdoc cref="VisitNumericCompanionPoints"/>
    internal void VisitInt64CompanionPoints(string field, Action<int, long> visitor)
    {
        var bkd = EnsureInt64BkdReader();
        RequireCompanionPoints(".bkdl", _int64BkdFailure);
        string companion = NumericPointFields.Companion(field);
        if (bkd is not null && bkd.HasField(companion))
            bkd.VisitAll(companion, visitor);
    }

    // Segments without recorded versions are older than companion points, so everything can be rebuilt.
    private void RequireCompanionPoints(string suffix, Exception? failure)
    {
        if (_info.RecordsFile(suffix) && !_files.Exists(suffix))
            throw new FileNotFoundException($"Segment '{_info.SegmentId}' has lost its '{suffix}' file, which can hold the only copy of some values.", _info.SegmentId + suffix);
        if (failure is not null && _info.HasFormatVersions)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private static List<(int DocId, T Value)> OncePerDocument<T>(List<(int DocId, T Value)> first, List<(int DocId, T Value)> second)
    {
        if (second.Count == 0)
            return first;
        var seen = new HashSet<int>(first.Count + second.Count);
        var merged = new List<(int DocId, T Value)>(first.Count + second.Count);
        foreach (var hit in first)
        {
            if (seen.Add(hit.DocId))
                merged.Add(hit);
        }
        foreach (var hit in second)
        {
            if (seen.Add(hit.DocId))
                merged.Add(hit);
        }
        return merged;
    }

    /// <summary>Returns <see langword="true"/> when the document contains at least one value for the named field.</summary>
    public bool HasFieldValue(string field, int docId)
    {
        if (TryGetFieldLengths(field, out var lengths) &&
            (uint)docId < (uint)lengths.Length &&
            lengths[docId] > 0)
        {
            return true;
        }

        if (TryGetNumericValue(field, docId, out _) ||
            TryGetInt64Value(field, docId, out _) ||
            TryGetSortedDocValue(field, docId, out _) ||
            TryGetSortedSetDocValues(field, docId, out var sortedSetValues) && sortedSetValues.Count > 0 ||
            TryGetSortedNumericDocValues(field, docId, out var sortedNumericValues) && sortedNumericValues.Count > 0 ||
            TryGetSortedInt64DocValues(field, docId, out var sortedInt64Values) && sortedInt64Values.Count > 0 ||
            TryGetBinaryDocValues(field, docId, out var binaryValues) && binaryValues.Count > 0)
        {
            return true;
        }

        if (_vectorPaths.ContainsKey(field) && GetVector(field, docId) is { Length: > 0 })
            return true;

        return StoredReader is not null && StoredReader.HasField(docId, field);
    }

    /// <summary>
    /// Lazily opens the BKD reader for this segment if a .bkd file is present.
    /// Returns null when there is no BKD file or it cannot be opened.
    /// </summary>
    private Codecs.Bkd.BKDReader? EnsureBkdReader()
    {
        if (Volatile.Read(ref _bkdReaderLoaded)) return _bkdReader;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            if (_bkdReaderLoaded) return _bkdReader;

            if (_files.Exists(".bkd"))
            {
                try
                {
                    _bkdReader = Codecs.Bkd.BKDReader.Open(_files.OpenInput(".bkd"));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    // Corrupt or unreadable .bkd: fall back to the linear scan path.
                    _bkdReader = null;
                    _bkdFailure = ex;
                }
            }
            Volatile.Write(ref _bkdReaderLoaded, true);
        }
        return _bkdReader;
    }

    /// <summary>
    /// Lazily opens the 64-bit integer BKD reader for this segment if a .bkdl file is present.
    /// Returns null when there is no file or it cannot be opened.
    /// </summary>
    private Codecs.Bkd.Int64BKDReader? EnsureInt64BkdReader()
    {
        if (Volatile.Read(ref _int64BkdReaderLoaded)) return _int64BkdReader;

        var lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            if (_int64BkdReaderLoaded) return _int64BkdReader;

            if (_files.Exists(".bkdl"))
            {
                try
                {
                    _int64BkdReader = Codecs.Bkd.Int64BKDReader.Open(_files.OpenInput(".bkdl"));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    // Corrupt or unreadable .bkdl: fall back to the linear scan path.
                    _int64BkdReader = null;
                    _int64BkdFailure = ex;
                }
            }
            Volatile.Write(ref _int64BkdReaderLoaded, true);
        }
        return _int64BkdReader;
    }

    /// <summary>Returns whether this segment has vector data.</summary>
    public bool HasVectors => _vectorPaths.Count > 0;

    /// <summary>Reads the vector for a given document from the first available vector field (legacy convenience).</summary>
    public float[]? GetVector(int docId)
    {
        foreach (var fieldName in _vectorPaths.Keys)
        {
            var result = ReadVectorFromField(fieldName, docId);
            if (result is not null)
                return result;
        }
        return null;
    }

    /// <summary>Reads the vector for a given document on the named vector field.</summary>
    public float[]? GetVector(string fieldName, int docId)
    {
        if (ReadVectorFromField(fieldName, docId) is { } vec)
            return vec;
        if (string.IsNullOrEmpty(fieldName) && _vectorPaths.Count == 1)
            return GetVector(docId);
        return null;
    }

    internal bool HasVector(string fieldName, int docId)
    {
        if (string.IsNullOrEmpty(fieldName) && _vectorPaths.Count == 1)
            fieldName = _vectorPaths.Keys.First();
        if (!_vectorFieldStates.TryGetValue(fieldName, out var state) || !EnsureVectorReadersLoaded(fieldName, state))
            return false;
        if (state.Vector is { HasPersistedPresence: true } vector)
            return vector.HasVector(docId);
        if (state.QuantisedVector is { HasPersistedPresence: true } quantised)
            return quantised.HasVector(docId);
        // Legacy dense bodies have no presence. Persisted graph membership is authoritative.
        if (FindVectorField(fieldName)?.HasHnsw == true)
            return GetHnswGraph(fieldName)?.ContainsNode(docId) == true;
        throw new InvalidDataException($"UnsupportedMigrationPath: v1 vector field '{fieldName}' has no authoritative persisted presence; rebuild it from source documents.");
    }

    /// <summary>
    /// Returns the stored vector for an exact scan without allocating. Float32 vectors are
    /// borrowed from the mapped file; other stored forms decode into <paramref name="scratch"/>,
    /// which must have the field's dimension. Returns an empty span when the document has no
    /// vector. The span is valid only while the caller's query pin holds this state.
    /// </summary>
    internal ReadOnlySpan<float> BorrowVector(string fieldName, int docId, Span<float> scratch)
    {
        if (string.IsNullOrEmpty(fieldName) && _vectorPaths.Count == 1)
            fieldName = _vectorPaths.Keys.First();
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState)
            || !EnsureVectorReadersLoaded(fieldName, fieldState) || !HasVector(fieldName, docId))
            return default;

        if (fieldState.Vector is { } vectorReader)
            return vectorReader.ReadVectorSpan(docId, scratch);
        if (fieldState.QuantisedVector is { } quantisedVectorReader)
        {
            quantisedVectorReader.ReadVector(docId, scratch);
            return scratch;
        }
        return default;
    }

    internal bool TryCopyVectorTo(string fieldName, int docId, Span<float> destination)
    {
        if (string.IsNullOrEmpty(fieldName) && _vectorPaths.Count == 1)
            fieldName = _vectorPaths.Keys.First();

        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState))
        {
            destination.Clear();
            return false;
        }

        if (!EnsureVectorReadersLoaded(fieldName, fieldState) || !HasVector(fieldName, docId))
        {
            destination.Clear();
            return false;
        }

        if (fieldState.Vector is { } vectorReader)
        {
            vectorReader.ReadVector(docId, destination);
            return true;
        }

        if (fieldState.QuantisedVector is { } quantisedVectorReader)
        {
            quantisedVectorReader.ReadVector(docId, destination);
            return true;
        }

        destination.Clear();
        return false;
    }

    internal bool UsesBbqOsq(string fieldName)
    {
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState)
            || !EnsureVectorReadersLoaded(fieldName, fieldState))
            return false;

        return fieldState.QuantisedVector?.StorageKind == QuantisedVectorStorageKind.BbqOsqCanonicalInt8;
    }

    internal VectorScoringGeneration GetVectorScoringGeneration(string fieldName)
    {
        VectorFieldInfo? field = _info.VectorFields.FirstOrDefault(candidate =>
            string.Equals(candidate.FieldName, fieldName, StringComparison.Ordinal));
        if (field is null)
            throw new InvalidDataException($"Vector field '{fieldName}' has no segment metadata.");

        return field.Quantisation switch
        {
            VectorQuantisation.None => VectorScoringGeneration.Float32,
            VectorQuantisation.Int8 => VectorScoringGeneration.Int8Scalar,
            VectorQuantisation.BBQ when UsesBbqOsq(fieldName) => VectorScoringGeneration.BbqOsqV3,
            VectorQuantisation.BBQ => VectorScoringGeneration.LegacyBbqSign,
            _ => throw new InvalidDataException(
                $"Vector field '{fieldName}' has unsupported quantisation '{field.Quantisation}'."),
        };
    }

    private float[]? ReadVectorFromField(string fieldName, int docId)
    {
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState)
            || !EnsureVectorReadersLoaded(fieldName, fieldState) || !HasVector(fieldName, docId))
            return null;

        if (fieldState.Vector is { } vectorReader)
            return vectorReader.ReadVector(docId);
        return fieldState.QuantisedVector?.ReadVector(docId);
    }

    private bool EnsureVectorReadersLoaded(string fieldName, VectorFieldState fieldState)
    {
        if (fieldState.Vector is not null || fieldState.QuantisedVector is not null)
            return true;
        if (!_vectorPaths.TryGetValue(fieldName, out var path))
            return false;

        lock (fieldState.LoadLock)
        {
            if (fieldState.Vector is not null || fieldState.QuantisedVector is not null)
                return true;

            if (_vectorQuantisation.TryGetValue(fieldName, out var quantisation)
                && quantisation != VectorQuantisation.None)
            {
                var vector = QuantisedVectorReader.Open(_files.OpenInput(path));
                try
                {
                    ValidateVectorMetadata(fieldName, vector.DocCount, vector.Dimension);
                    if (vector.Quantisation != quantisation)
                        throw new InvalidDataException("Vector quantisation does not match segment metadata.");
                    fieldState.SetQuantisedVector(vector);
                }
                catch { vector.Dispose(); throw; }
            }
            else
            {
                var vector = VectorReader.Open(_files.OpenInput(path));
                try
                {
                    ValidateVectorMetadata(fieldName, vector.VectorCount, vector.Dimension);
                    fieldState.SetVector(vector);
                }
                catch { vector.Dispose(); throw; }
            }
            return true;
        }
    }

    private void ValidateVectorMetadata(string fieldName, int docCount, int dimension)
    {
        var field = _info.VectorFields.FirstOrDefault(field => field.FieldName == fieldName);
        if (docCount != _info.DocCount || (field is not null && dimension != field.Dimension))
            throw new InvalidDataException("Vector body count or dimension does not match segment metadata.");
    }

    /// <summary>Returns the field names with vector data in this segment.</summary>
    public IReadOnlyCollection<string> VectorFieldNames => _vectorPaths.Keys;

    /// <summary>
    /// Returns the (lazy-loaded) HNSW graph for the given vector field, or null if no graph exists.
    /// Thread-safe; the first caller materialises the graph and subsequent callers reuse it.
    /// </summary>
    internal HnswGraph? GetHnswGraph(string fieldName)
    {
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState))
            return null;
        if (fieldState.GraphLoaded)
            return fieldState.Graph;

        lock (fieldState.LoadLock)
        {
            if (fieldState.GraphLoaded)
                return fieldState.Graph;

            string hnswExtension = VectorFileExtension(fieldName, "hnsw");
            HnswGraph? graph = null;

            if (_files.Exists(hnswExtension) && EnsureVectorReadersLoaded(fieldName, fieldState))
            {
                IVectorSource? src = null;
                if (fieldState.Vector is { } vr)
                    src = new VectorReaderSource(vr);
                else if (fieldState.QuantisedVector is { } qr)
                    src = new QuantisedVectorSource(qr);

                if (src is not null)
                {
                    bool? expectedNormalised = _info.VectorFields
                        .FirstOrDefault(vf => vf.FieldName == fieldName)?.Normalised;
                    graph = HnswReader.Read(_files.OpenInput(hnswExtension), src, expectedNormalised, docIdRemap: null);
                }
            }
            fieldState.SetGraph(graph);
            return graph;
        }
    }

    /// <summary>
    /// Returns the (lazy-loaded) Float32 vector graph for an unquantised field that declares one
    /// (ADR052), or null. A graph that fails its checksum or validation is never exposed and the
    /// failure is remembered; a transient I/O failure is reported but retried on the next call.
    /// <paramref name="unavailableReason"/> names the failure and queries search exactly.
    /// </summary>
    internal VectorGraph? GetVectorGraph(string fieldName, out string? unavailableReason)
    {
        unavailableReason = null;
        VectorFieldInfo? field = FindVectorField(fieldName);
        if (field is not { HasGraph: true, Quantisation: VectorQuantisation.None }
            || !_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState))
            return null;
        if (fieldState.VectorGraphLoaded)
        {
            unavailableReason = fieldState.VectorGraphFailure;
            return fieldState.VectorGraph;
        }

        lock (fieldState.LoadLock)
        {
            if (!fieldState.VectorGraphLoaded)
            {
                VectorGraph? graph = null;
                string? failure = null;
                try
                {
                    if (_graphValidation is not null && _graphValidation.TryGetFailure(fieldName, out string? known))
                    {
                        failure = known;
                    }
                    else if (!EnsureVectorReadersLoaded(fieldName, fieldState)
                        || fieldState.Vector is not { HasPersistedPresence: true } vectors)
                    {
                        failure = "the field has no Float32 vectors with persisted presence";
                    }
                    else
                    {
                        string extension = Path.GetFileName(VectorFieldFiles.GraphFile(_basePath, field))[_info.SegmentId.Length..];
                        bool validated = _graphValidation?.IsValidated(fieldName) == true;
                        graph = VectorGraphReader.Read(_files.OpenInput(extension), new VectorGraphReader.Expectation(
                            field.Dimension, field.Normalised, _info.DocCount, vectors.HasVector), fullValidation: !validated);
                        _graphValidation?.RecordValidated(fieldName);
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or CodecFileException or EndOfStreamException)
                {
                    // Structural, checksum or truncated-body failure: the file itself is bad, so
                    // remember it for this state and for every later state of the same reader.
                    // EndOfStreamException is an IOException but never transient here.
                    failure = ex.Message;
                    _graphValidation?.RecordFailure(fieldName, failure);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A transient open failure (sharing violation, handle exhaustion) must not
                    // disable the graph for the reader's lifetime: report it and retry next query.
                    unavailableReason = ex.Message;
                    return null;
                }

                fieldState.SetVectorGraph(graph, failure);
            }

            unavailableReason = fieldState.VectorGraphFailure;
            return fieldState.VectorGraph;
        }
    }

    /// <summary>
    /// Returns the segment metadata for a vector field. A loop rather than a capturing lambda: this
    /// runs once per scored vector, and a captured parameter would allocate on every call.
    /// </summary>
    private VectorFieldInfo? FindVectorField(string fieldName)
    {
        foreach (VectorFieldInfo field in _info.VectorFields)
        {
            if (string.Equals(field.FieldName, fieldName, StringComparison.Ordinal))
                return field;
        }
        return null;
    }

    /// <summary>Returns the field's Float32 vector reader, or null for quantised or absent fields.</summary>
    internal VectorReader? GetFloat32VectorReader(string fieldName)
    {
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState)
            || !EnsureVectorReadersLoaded(fieldName, fieldState))
            return null;
        return fieldState.Vector;
    }

    private static Dictionary<string, Dictionary<int, double>> ReadNumericIndex(string filePath)
    {
        using var input = new IndexInput(filePath);
        return ReadNumericIndex(input);
    }

    private static Dictionary<string, Dictionary<int, double>> ReadNumericIndex(IndexInput input)
        => NumericIndexCodec.ReadDouble(input);

    private static Dictionary<string, Dictionary<int, long>> ReadInt64Index(string filePath)
    {
        using var input = new IndexInput(filePath);
        return ReadInt64Index(input);
    }

    private static Dictionary<string, Dictionary<int, long>> ReadInt64Index(IndexInput input)
        => NumericIndexCodec.ReadInt64(input);

    /// <summary>Returns the segment-relative name of a vector field's file with the given extension.</summary>
    private string VectorFileExtension(string fieldName, string extension)
    {
        foreach (VectorFieldInfo field in _info.VectorFields)
        {
            if (string.Equals(field.FieldName, fieldName, StringComparison.Ordinal))
                return Path.GetFileName(VectorFilePaths.ForStem(_basePath, VectorFieldFiles.StemOf(field), extension))[_info.SegmentId.Length..];
        }

        return Path.GetFileName(VectorFilePaths.ForStem(_basePath, VectorFilePaths.Sanitise(fieldName), extension))[_info.SegmentId.Length..];
    }
}
