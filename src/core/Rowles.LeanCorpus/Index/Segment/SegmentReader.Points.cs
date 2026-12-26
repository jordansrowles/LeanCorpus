using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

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
}
