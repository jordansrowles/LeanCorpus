using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Partial class containing sorting functionality for search results.
/// </summary>
public sealed partial class IndexSearcher
{
    internal enum SearchExecutionCheckpoint
    {
        BeforeQueryRewrite,
        AfterQueryRewrite,
        BeforePrecompute,
        AfterPrecompute,
        BeforeSegment,
        AfterSegment,
        BeforeFilterBitmap,
        AfterFilterBitmap,
        BeforeSpatialTraversal
    }

    internal Action<SearchExecutionCheckpoint>? SearchExecutionCheckpointForTesting { get; set; }

    internal bool EnableSortedSearchDiagnosticsForTesting { get; set; }

    private int _lastSortedSearchPeakCandidateCountForTesting;

    internal int LastSortedSearchPeakCandidateCountForTesting
        => System.Threading.Volatile.Read(ref _lastSortedSearchPeakCandidateCountForTesting);

    private void ResetSortedSearchPeakCandidateCountForTesting()
    {
        if (EnableSortedSearchDiagnosticsForTesting)
            System.Threading.Interlocked.Exchange(ref _lastSortedSearchPeakCandidateCountForTesting, 0);
    }

    private void RecordSortedSearchPeakCandidateCountForTesting(int candidateCount)
    {
        if (!EnableSortedSearchDiagnosticsForTesting)
            return;

        int current;
        while ((current = System.Threading.Volatile.Read(ref _lastSortedSearchPeakCandidateCountForTesting)) < candidateCount)
        {
            if (System.Threading.Interlocked.CompareExchange(
                    ref _lastSortedSearchPeakCandidateCountForTesting,
                    candidateCount,
                    current) == current)
                return;
        }
    }

    /// <summary>Searches using an ordered list of sort fields.</summary>
    public TopDocs Search(Query query, int topN, params SortField[] sorts)
        => Search(query, topN, (IReadOnlyList<SortField>)sorts, SearchOptions.Default);

    /// <summary>Searches using an ordered list of sort fields and resource controls.</summary>
    public TopDocs Search(
        Query query,
        int topN,
        IReadOnlyList<SortField> sorts,
        SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sorts);
        if (sorts.Count == 0)
            throw new ArgumentException("At least one sort field is required.", nameof(sorts));
        if (sorts.Count == 1)
            return Search(query, topN, sorts[0], options);
        FieldUsageGuard.RequireSort(_readers, sorts);
        if (topN <= 0)
            return TopDocs.Empty;

        ArgumentNullException.ThrowIfNull(options);
        ValidateSortedTopNBudget(topN, options);
        topN = NormaliseTopN(topN);
        ResetSortedSearchPeakCandidateCountForTesting();

        var budget = new SearchExecutionBudget(this, options);
        if (budget.Checkpoint(SearchExecutionCheckpoint.BeforeQueryRewrite))
            return budget.EmptyPartialResult();

        Query rewrittenQuery = RewriteQuery(query);
        ValidateQueryComposition(rewrittenQuery);
        if (budget.Checkpoint(SearchExecutionCheckpoint.AfterQueryRewrite))
            return budget.EmptyPartialResult();

        var strategy = new FieldSortCollectorStrategy(this, topN, sorts);
        return SearchWithBudgetedCollector(rewrittenQuery, strategy, budget);
    }

    /// <summary>
    /// Returns the next page after a result from the same searcher snapshot.
    /// </summary>
    public TopDocs SearchAfter(
        ScoreDoc after,
        Query query,
        int topN,
        params SortField[] sorts)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sorts);
        if (topN <= 0)
            return TopDocs.Empty;
        if ((uint)after.DocId >= (uint)_totalDocCount)
            throw new ArgumentOutOfRangeException(
                nameof(after),
                "The search-after document is outside this searcher snapshot.");
        if (sorts.Length == 0)
            sorts = [SortField.Score];
        FieldUsageGuard.RequireSort(_readers, sorts);
        topN = NormaliseTopN(topN);

        ITopNCollectorStrategy strategy = sorts.Length == 1
            && sorts[0].Type == SortFieldType.Score
            && sorts[0].Descending
            ? new ScoreAfterCollectorStrategy(after, topN)
            : new FieldAfterCollectorStrategy(this, after, topN, sorts);
        return SearchWithCollectorStrategy(query, strategy);
    }

    /// <summary>
    /// Returns the next page after explicit typed sort values.
    /// </summary>
    /// <remarks>
    /// This overload allows callers to retain a product-level stable tie-break
    /// instead of using the internal document ID as the cursor boundary. The next page starts
    /// after the given values, so documents with exactly these values are left out, also those
    /// that did not fit on the last page. End <paramref name="sorts"/> with a field that is
    /// different for every document, such as an ID, or use the overload that takes a
    /// <see cref="ScoreDoc"/>.
    /// </remarks>
    public TopDocs SearchAfter(
        IReadOnlyList<SearchAfterValue> afterValues,
        Query query,
        int topN,
        IReadOnlyList<SortField> sorts)
    {
        ArgumentNullException.ThrowIfNull(afterValues);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sorts);
        if (sorts.Count == 0)
            throw new ArgumentException("At least one sort field is required.", nameof(sorts));
        if (afterValues.Count != sorts.Count)
            throw new ArgumentException("The search-after value count must match the sort field count.", nameof(afterValues));
        if (topN <= 0)
            return TopDocs.Empty;
        FieldUsageGuard.RequireSort(_readers, sorts);

        for (int i = 0; i < sorts.Count; i++)
        {
            SearchAfterValue value = afterValues[i];
            SortField sort = sorts[i];
            if (value.Type != sort.Type)
                throw new ArgumentException($"Search-after value {i} has type '{value.Type}', expected '{sort.Type}'.", nameof(afterValues));
            bool spatialType = value.Type is SortFieldType.GeoDistance or SortFieldType.XYDistance;
            if (value.IsMissing && !spatialType)
                throw new ArgumentException("Only spatial distance boundaries can be missing.", nameof(afterValues));
            if ((value.Type is SortFieldType.Score or SortFieldType.Numeric && !double.IsFinite(value.NumericValue))
                || (spatialType && !value.IsMissing && !double.IsFinite(value.NumericValue)))
                throw new ArgumentException("Search-after numeric values must be finite.", nameof(afterValues));
            if (value.Type == SortFieldType.String && value.StringValue is null)
                throw new ArgumentException("Search-after string values cannot be null.", nameof(afterValues));
        }

        var strategy = new FieldAfterCollectorStrategy(this, afterValues, NormaliseTopN(topN), sorts);
        return SearchWithCollectorStrategy(query, strategy);
    }

    /// <summary>Captures the typed sort values for a result boundary.</summary>
    public SearchAfterValue[] CaptureSortValues(ScoreDoc document, IReadOnlyList<SortField> sorts)
    {
        ArgumentNullException.ThrowIfNull(sorts);
        CursorSortValue[] values = CaptureCursorSortValues(document, sorts);
        var result = new SearchAfterValue[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            result[i] = values[i].Type switch
            {
                SortFieldType.Score or SortFieldType.Numeric => SearchAfterValue.FromNumeric(values[i].Type, values[i].Numeric),
                SortFieldType.GeoDistance or SortFieldType.XYDistance => values[i].IsMissing
                    ? SearchAfterValue.FromMissingNumeric(values[i].Type)
                    : SearchAfterValue.FromNumeric(values[i].Type, values[i].Numeric),
                SortFieldType.DocId or SortFieldType.Int64 => SearchAfterValue.FromInt64(values[i].Type, values[i].Int64),
                SortFieldType.String => SearchAfterValue.FromString(values[i].String ?? string.Empty),
                _ => throw new NotSupportedException($"Sort type '{values[i].Type}' is not cursor-compatible.")
            };
        }

        return result;
    }

    /// <summary>
    /// Searches with a custom sort order instead of relevance ranking.
    /// Matching documents are collected, then a heap-select picks the top-N
    /// by the requested field without performing a full sort over every match.
    /// </summary>
    public TopDocs Search(Query query, int topN, SortField sort)
        => Search(query, topN, sort, SearchOptions.Default);

    /// <summary>
    /// Searches with a custom sort order and resource controls.
    /// Honours <see cref="SearchOptions.Timeout"/>, <see cref="SearchOptions.CancellationToken"/>,
    /// and <see cref="SearchOptions.MaxResultBytes"/>.
    /// </summary>
    public TopDocs Search(Query query, int topN, SortField sort, SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(options);

        if (sort.Type == SortFieldType.Score && sort.Descending)
            return Search(query, topN, options);

        if (topN <= 0)
            return TopDocs.Empty;
        FieldUsageGuard.RequireSort(_readers, [sort]);

        ValidateSortedTopNBudget(topN, options);
        topN = NormaliseTopN(topN);
        ResetSortedSearchPeakCandidateCountForTesting();

        var budget = new SearchExecutionBudget(this, options);
        if (budget.Checkpoint(SearchExecutionCheckpoint.BeforeQueryRewrite))
            return budget.EmptyPartialResult();

        Query rewrittenQuery = RewriteQuery(query);
        ValidateQueryComposition(rewrittenQuery);
        if (budget.Checkpoint(SearchExecutionCheckpoint.AfterQueryRewrite))
            return budget.EmptyPartialResult();

        if (!sort.Descending
            && (sort.Type is SortFieldType.GeoDistance or SortFieldType.XYDistance)
            && TrySearchBestFirstSpatial(rewrittenQuery, topN, sort, budget, out TopDocs nearest))
            return nearest;

        // Fast path: if the sort matches the index sort, iterate postings in doc-ID
        // order (which is sort-key order) and stop after collecting topN live docs.
        if (_readers.Count > 0 && rewrittenQuery is TermQuery tq
            && TryGetIndexSort(out var indexSort) && MatchesSort(sort, indexSort))
        {
            return SearchWithIndexSortEarlyTermination(tq, topN, sort, budget);
        }

        var strategy = new FieldSortCollectorStrategy(this, topN, [sort]);
        return SearchWithBudgetedCollector(rewrittenQuery, strategy, budget);
    }

    private static void ValidateSortedTopNBudget(int topN, SearchOptions options)
    {
        long topNBytes = checked((long)topN * Scoring.ScoreDoc.EstimatedBytes);
        if (topNBytes > options.MaxResultBytes)
            throw new ArgumentException(
                $"MaxResultBytes ({options.MaxResultBytes}) is smaller than the requested top-N heap ({topNBytes} bytes).",
                nameof(options));
    }

    private TopDocs SearchWithBudgetedCollector(
        Query query,
        ITopNCollectorStrategy strategy,
        SearchExecutionBudget budget)
    {
        using var fuzzyExecutionScope = PushFuzzyQueryExecutionContext();

        if (_readers.Count == 0)
            return TopDocs.Empty;

        if (budget.Checkpoint(SearchExecutionCheckpoint.BeforePrecompute))
            return strategy.ToTopDocs().AsPartial();

        // These query families coordinate results across segments themselves, and pass each match on as they find it.
        if (query is MoreLikeThisQuery or RrfQuery or BlockJoinQuery)
        {
            var stop = new SearchStop(budget.Options, budget.Stopwatch, budget.DeadlineTicks);
            TopDocs coordinated = SearchCore(query, 1, new StrategySideCollector(strategy), stop);
            TopDocs coordinatedResult = strategy.ToTopDocs();
            return coordinated.IsPartial || budget.IsStopped ? coordinatedResult.AsPartial() : coordinatedResult;
        }

        Dictionary<(string Field, string Term), int>? globalDFs = PrecomputeWithResourceChecks(
            query,
            budget.Options,
            budget.Stopwatch,
            budget.DeadlineTicks);
        if (globalDFs is null || budget.Checkpoint(SearchExecutionCheckpoint.AfterPrecompute))
            return strategy.ToTopDocs().AsPartial();

        bool partial = false;
        if (CanSearchSegmentsInParallel()
            && budget.CanRunParallel
            && strategy is IParallelTopNCollectorStrategy parallelStrategy)
        {
            var mergeLock = new Lock();
            Parallel.ForEach(
                _readers,
                new ParallelOptions { MaxDegreeOfParallelism = ResolvedSearchConcurrency },
                reader =>
                {
                    var workerStrategy = parallelStrategy.CreateWorker();
                    var workerCollector = new TopNCollector(workerStrategy);
                    ExecuteQuery(query, reader, globalDFs, ref workerCollector);
                    lock (mergeLock)
                        parallelStrategy.MergeWorker(workerStrategy);
                });
        }
        else
        {
            foreach (SegmentReader reader in _readers)
            {
                if (budget.Checkpoint(SearchExecutionCheckpoint.BeforeSegment))
                {
                    partial = true;
                    break;
                }

                var collector = new TopNCollector(strategy);
                ExecuteQuery(query, reader, globalDFs, ref collector);
                if (budget.Checkpoint(SearchExecutionCheckpoint.AfterSegment))
                {
                    partial = true;
                    break;
                }
            }
        }

        TopDocs result = strategy.ToTopDocs();
        return partial || budget.IsStopped ? result.AsPartial() : result;
    }

    private sealed class StrategySideCollector(ITopNCollectorStrategy strategy) : ISideCollector
    {
        public void Collect(int globalDocId, float score, SegmentReader reader, int localDocId) => strategy.Collect(globalDocId, score);
    }

    private double ResolveNumeric(int globalId, string fieldName)
        => ResolveNumeric(globalId, fieldName, SortValueSelector.Min);

    internal bool TryResolveNumericValue(int globalId, string fieldName, out double value)
    {
        int readerOrdinal = FindReaderOrdinal(globalId);
        if (readerOrdinal >= 0)
        {
            return _readers[readerOrdinal].TryGetNumericValue(
                fieldName,
                globalId - _docBases[readerOrdinal],
                out value);
        }

        value = 0;
        return false;
    }

    private double ResolveNumeric(int globalId, string fieldName, SortValueSelector selector)
        => FindNumeric(globalId, fieldName, selector) ?? 0;

    /// <summary>Returns the value to sort by, or null when the document does not have the field.</summary>
    private double? FindNumeric(
        int globalId,
        string fieldName,
        SortValueSelector selector)
    {
        int readerOrdinal = FindReaderOrdinal(globalId);
        if (readerOrdinal >= 0)
        {
            var reader = _readers[readerOrdinal];
            int localDocId = globalId - _docBases[readerOrdinal];
            if (reader.TryGetNumericSortValue(fieldName, localDocId, selector, out double value))
                return value;
        }
        if (FindStoredSortValue(readerOrdinal, globalId, fieldName) is { } stored
            && double.TryParse(stored, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private long ResolveInt64(int globalId, string fieldName)
        => ResolveInt64(globalId, fieldName, SortValueSelector.Min);

    internal bool TryResolveInt64Value(int globalId, string fieldName, out long value)
    {
        int readerOrdinal = FindReaderOrdinal(globalId);
        if (readerOrdinal >= 0)
        {
            return _readers[readerOrdinal].TryGetInt64Value(
                fieldName,
                globalId - _docBases[readerOrdinal],
                out value);
        }

        value = 0;
        return false;
    }

    private int FindReaderOrdinal(int globalId)
    {
        int low = 0;
        int high = _readers.Count - 1;
        int result = -1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            if (_docBases[middle] <= globalId)
            {
                result = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return result >= 0
            && globalId < _docBases[result] + _readers[result].MaxDoc
                ? result
                : -1;
    }

    private long ResolveInt64(int globalId, string fieldName, SortValueSelector selector)
        => FindInt64(globalId, fieldName, selector) ?? 0;

    /// <summary>Returns the value to sort by, or null when the document does not have the field.</summary>
    private long? FindInt64(
        int globalId,
        string fieldName,
        SortValueSelector selector)
    {
        int readerOrdinal = FindReaderOrdinal(globalId);
        if (readerOrdinal >= 0)
        {
            if (_readers[readerOrdinal].TryGetInt64SortValue(fieldName, globalId - _docBases[readerOrdinal], selector, out long value))
                return value;
        }
        if (FindStoredSortValue(readerOrdinal, globalId, fieldName) is { } stored
            && long.TryParse(stored, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private string ResolveString(int globalId, string fieldName)
        => ResolveString(globalId, fieldName, SortValueSelector.Min);

    private string ResolveString(int globalId, string fieldName, SortValueSelector selector)
        => FindString(globalId, fieldName, selector) ?? string.Empty;

    /// <summary>Returns the value to sort by, or null when the document does not have the field.</summary>
    private string? FindString(
        int globalId,
        string fieldName,
        SortValueSelector selector)
    {
        int readerOrdinal = FindReaderOrdinal(globalId);
        if (readerOrdinal >= 0)
        {
            var reader = _readers[readerOrdinal];
            int localDocId = globalId - _docBases[readerOrdinal];
            // The single-value column holds the last of several values, so the set comes first.
            if (reader.TryGetSortedSetBoundaryValue(fieldName, localDocId, selector == SortValueSelector.Max, out string value)
                || reader.TryGetSortedDocValue(fieldName, localDocId, out value))
                return value;
            if (reader.TryGetBinaryView(fieldName, localDocId, out var binaryValues)
                && binaryValues.Count > 0)
                return System.Text.Encoding.UTF8.GetString(binaryValues[0]);
        }
        return FindStoredSortValue(readerOrdinal, globalId, fieldName);
    }

    /// <summary>The value of a field that is stored but has no column, or null.</summary>
    private string? FindStoredSortValue(int readerOrdinal, int globalId, string fieldName)
        => readerOrdinal >= 0
            ? _readers[readerOrdinal].GetFirstStoredString(globalId - _docBases[readerOrdinal], fieldName)
            : null;

    private bool TryGetIndexSort(out SortField indexSortField)
    {
        indexSortField = default!;
        if (_readers.Count == 0) return false;

        SortField? commonSort = null;
        foreach (var reader in _readers)
        {
            var fields = reader.Info.IndexSortFields;
            if (fields is not { Count: 1 }
                || !IndexSort.TryParseSerialisedField(fields[0], out var readerSort))
            {
                return false;
            }

            // Legacy segments may advertise DocId ordering, but that pre-flush key is not
            // persisted through physical reordering. It cannot safely justify early termination.
            if (readerSort.Type == SortFieldType.DocId || (!reader.Info.HasFormatVersions && !reader.IsOrderedAsSearched(readerSort)))
                return false;

            // Before 4.4, a segment was written without seeing NaN as the smallest of a document's numbers, or whole
            // numbers that were not stored.
            if (readerSort.Type == SortFieldType.Numeric
                && (reader.HasNaNAmongRepeatedNumbers(readerSort.FieldName) || !reader.OrdersWholeNumbersAsSearched(readerSort)))
                return false;

            if (commonSort is not null && !MatchesSort(commonSort, readerSort))
                return false;

            commonSort = readerSort;
        }

        indexSortField = commonSort!;
        return true;
    }

    private static bool MatchesSort(SortField a, SortField b)
        => a.Type == b.Type && a.FieldName == b.FieldName
            && a.Descending == b.Descending && a.Selector == b.Selector && a.MissingFirst == b.MissingFirst
            && a.GeoOrigin == b.GeoOrigin && a.XYOrigin == b.XYOrigin;

    private TopDocs SearchWithIndexSortEarlyTermination(
        TermQuery tq,
        int topN,
        SortField sort,
        SearchExecutionBudget budget)
    {
        // Every segment is independently sorted. Its first topN live matches are
        // sufficient candidates for the global topN, but stopping after the first
        // full segment is not: a later segment may contain better sort keys. Merge
        // candidates into one globally bounded field-sort heap as each segment ends.
        var candidates = new FieldSortCollectorStrategy(this, topN, [sort]);
        int observedHits = 0;
        bool stopped = false;
        var qt = tq.CachedQualifiedTerm ??= string.Concat(tq.Field, "\x00", tq.Term);
        foreach (var reader in _readers)
        {
            stopped = budget.Checkpoint(SearchExecutionCheckpoint.BeforeSegment);
            if (stopped)
                break;

            using var pe = reader.GetPostingsEnum(qt);
            int segmentHits = 0;
            if (!pe.IsExhausted)
            {
                int docBase = reader.DocBase;
                bool hasDeletions = reader.HasDeletions;
                while (pe.MoveNext() && segmentHits < topN)
                {
                    int docId = pe.DocId;
                    if (hasDeletions && !reader.IsLive(docId)) continue;
                    candidates.Collect(docBase + docId, 1.0f);
                    segmentHits++;
                }
            }

            observedHits += segmentHits;
            stopped = budget.Checkpoint(SearchExecutionCheckpoint.AfterSegment);
            if (stopped)
                break;
        }

        TopDocs selected = candidates.ToTopDocs();
        // The sorted index lets us stop once the requested page is full, so the
        // hit count is intentionally bounded to the documents observed per segment.
        // Advertise that contract to callers rather than presenting the page
        // count as the complete query hit count.
        return new TopDocs(observedHits, selected.ScoreDocs, isPartial: true) { HasWholePage = !stopped };
    }

    internal sealed class SearchExecutionBudget
    {
        private readonly IndexSearcher _searcher;
        private readonly SearchOptions _options;
        private readonly System.Diagnostics.Stopwatch _stopwatch;
        private readonly long? _deadlineTicks;

        internal SearchExecutionBudget(IndexSearcher searcher, SearchOptions options)
        {
            _searcher = searcher;
            _options = options;
            _stopwatch = System.Diagnostics.Stopwatch.StartNew();
            _deadlineTicks = options.Timeout.HasValue
                ? _stopwatch.ElapsedTicks
                    + (long)(options.Timeout.Value.TotalSeconds * System.Diagnostics.Stopwatch.Frequency)
                : null;
        }

        internal SearchOptions Options => _options;
        internal System.Diagnostics.Stopwatch Stopwatch => _stopwatch;
        internal long? DeadlineTicks => _deadlineTicks;
        internal bool CanRunParallel
            => !_deadlineTicks.HasValue && !_options.CancellationToken.CanBeCanceled;

        internal bool IsStopped
            => _options.CancellationToken.IsCancellationRequested
                || (_deadlineTicks.HasValue && _stopwatch.ElapsedTicks >= _deadlineTicks.Value);

        internal bool Checkpoint(SearchExecutionCheckpoint checkpoint)
        {
            _searcher.SearchExecutionCheckpointForTesting?.Invoke(checkpoint);
            return IsStopped;
        }

        internal TopDocs EmptyPartialResult()
            => new(0, [], isPartial: true);
    }

    internal interface IParallelTopNCollectorStrategy
    {
        ITopNCollectorStrategy CreateWorker();
        void MergeWorker(ITopNCollectorStrategy worker);
    }
}
