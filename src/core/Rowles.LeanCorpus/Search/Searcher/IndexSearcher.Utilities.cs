using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Partial class containing utility methods (GetStoredFields, Explain, Suggest, SearchWithFacets, etc.).
/// </summary>
public sealed partial class IndexSearcher
{
    /// <summary>Retrieves stored fields for a global document ID.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetStoredFields(int globalDocId)
    {
        return GetStoredFields(globalDocId, null);
    }

    /// <summary>
    /// Retrieves stored fields for a global document ID, optionally filtering to the given set of field names.
    /// When <paramref name="fieldsToLoad"/> is null, all fields are returned.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetStoredFields(int globalDocId, ISet<string>? fieldsToLoad)
    {
        for (int i = 0; i < _readers.Count; i++)
        {
            int nextBase = i + 1 < _docBases.Length ? _docBases[i + 1] : _totalDocCount;
            if (globalDocId >= _docBases[i] && globalDocId < nextBase)
                return _readers[i].GetStoredFields(globalDocId - _docBases[i], fieldsToLoad);
        }
        return new Dictionary<string, IReadOnlyList<string>>();
    }

    /// <summary>Retrieves stored binary fields for a global document ID.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<byte[]>> GetStoredBinaryFields(int globalDocId)
    {
        return GetStoredBinaryFields(globalDocId, null);
    }

    /// <summary>
    /// Retrieves stored binary fields for a global document ID, optionally filtering to the given set of field names.
    /// When <paramref name="fieldsToLoad"/> is null, all fields are returned.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<byte[]>> GetStoredBinaryFields(int globalDocId, ISet<string>? fieldsToLoad)
    {
        for (int i = 0; i < _readers.Count; i++)
        {
            int nextBase = i + 1 < _docBases.Length ? _docBases[i + 1] : _totalDocCount;
            if (globalDocId >= _docBases[i] && globalDocId < nextBase)
                return _readers[i].GetStoredBinaryFields(globalDocId - _docBases[i], fieldsToLoad);
        }

        return new Dictionary<string, IReadOnlyList<byte[]>>();
    }

    private void LogSlowQuery(Query query, TimeSpan elapsed, TopDocs result)
    {
        if (_config.SlowQueryLog is not { } log || !log.IsSlow(elapsed))
            return;

        Explanation? explanation = null;
        if (log.IncludeExplain && result.ScoreDocs.Length > 0)
        {
            int topDocId = result.ScoreDocs[0].DocId;
            explanation = query switch
            {
                TermQuery term => Explain(term, topDocId),
                VectorQuery vector => Explain(vector, topDocId),
                _ => null
            };
        }
        log.Log(query, elapsed, result.TotalHits, explanation?.ToString());
    }

    private static string VectorGraphStrategy(Diagnostics.VectorSearchRoute route, bool withFilter)
    {
        string strategy = route == Diagnostics.VectorSearchRoute.Graph
            ? "Float32 vector graph with exact rescoring"
            : $"exact Float32 scan (vector graph not used: {route})";
        return withFilter ? strategy + " + filter" : strategy;
    }

    private static string ExactVectorStrategy(
        VectorQuantisation quantisation,
        bool retiredGraphIgnored,
        bool withFilter)
    {
        string strategy = quantisation switch
        {
            VectorQuantisation.None => "exact Float32 scan",
            VectorQuantisation.Int8 => "exact decoded Int8 scan",
            _ => "flat-scan",
        };
        if (withFilter)
            strategy += " + filter";
        if (retiredGraphIgnored)
            strategy += " (stored HNSW graph ignored because graph search is retired)";
        return strategy;
    }

    /// <summary>Executes a query and returns both top-N results and facet counts for the specified fields.</summary>
    public (TopDocs Results, IReadOnlyList<FacetResult> Facets) SearchWithFacets(
        Query query, int topN, params string[] facetFields)
        => SearchWithFacetsCore(query, topN, new FacetsSideCollector(facetFields, _readers, _config.MaxExactFacetBuckets));

    /// <summary>Executes the shared facet collection path for advanced requests.</summary>
    public (TopDocs Results, IReadOnlyList<FacetResult> Facets) SearchWithFacetRequests(
        Query query, int topN, IReadOnlyList<IFacetRequest> facetRequests)
        => SearchWithFacetsCore(query, topN, new FacetsSideCollector(facetRequests, _readers, _config.MaxExactFacetBuckets));

    /// <summary>Executes an exhaustive facet request with cooperative cancellation.</summary>
    public (TopDocs Results, IReadOnlyList<FacetResult> Facets) SearchWithFacetRequests(
        Query query,
        int topN,
        IReadOnlyList<IFacetRequest> facetRequests,
        CancellationToken cancellationToken)
        => SearchWithFacetsCore(query, topN, new FacetsSideCollector(
            facetRequests, _readers, _config.MaxExactFacetBuckets, cancellationToken));

    /// <summary>
    /// Executes a drill-down search and computes facet counts with the selected
    /// dimension's own constraint removed from its count scope.
    /// </summary>
    /// <param name="query">The drill-down query containing the base query and selections.</param>
    /// <param name="topN">The maximum number of filtered hits to return.</param>
    /// <param name="facetRequests">The facet requests to evaluate with sideways scopes.</param>
    /// <returns>Filtered hits and facet results calculated using their sideways scopes.</returns>
    public (TopDocs Results, IReadOnlyList<FacetResult> Facets) SearchWithDrillSideways(
        DrillDownQuery query, int topN, params IFacetRequest[] facetRequests)
    {
        ArgumentNullException.ThrowIfNull(facetRequests);
        return SearchWithDrillSideways(query, topN, (IReadOnlyList<IFacetRequest>)facetRequests);
    }

    /// <summary>
    /// Executes a drill-down search and computes facet counts with the selected
    /// dimension's own constraint removed from its count scope.
    /// </summary>
    /// <remarks>
    /// The filtered hits use all selections. A selected dimension's facet scope
    /// keeps every other dimension selected, while an unselected dimension uses
    /// the complete drill-down query. All scopes are derived from one base-query
    /// match traversal.
    /// </remarks>
    public (TopDocs Results, IReadOnlyList<FacetResult> Facets) SearchWithDrillSideways(
        DrillDownQuery query, int topN, IReadOnlyList<IFacetRequest> facetRequests)
        => SearchWithDrillSideways(query, topN, facetRequests, CancellationToken.None);

    /// <summary>Executes drill-sideways facet collection with cooperative cancellation.</summary>
    public (TopDocs Results, IReadOnlyList<FacetResult> Facets) SearchWithDrillSideways(
        DrillDownQuery query,
        int topN,
        IReadOnlyList<IFacetRequest> facetRequests,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(facetRequests);
        for (int i = 0; i < facetRequests.Count; i++)
            ArgumentNullException.ThrowIfNull(facetRequests[i]);

        if (facetRequests.Count == 0)
            return (Search(query, topN, cancellationToken), []);

        var collector = new DrillSidewaysSideCollector(query, facetRequests, _readers, _config.MaxExactFacetBuckets, cancellationToken);
        SearchWithSideCollector(query.BaseQuery, topN, collector);
        return (Search(query, topN, cancellationToken), collector.GetFacets());
    }

    private (TopDocs Results, IReadOnlyList<FacetResult> Facets) SearchWithFacetsCore(
        Query query, int topN, FacetsSideCollector sideCollector)
    {
        var (results, _) = SearchWithSideCollector(query, topN, sideCollector);
        return (results, sideCollector.GetResults());
    }

    #region Aggregations

    /// <summary>
    /// Executes a search query and computes numeric aggregations over matching documents.
    /// </summary>
    public (TopDocs Results, AggregationResult[] Aggregations) SearchWithAggregations(
        Query query, int topN, params AggregationRequest[] aggregations)
    {
        if (aggregations.Length == 0)
            return (Search(query, topN), []);

        RequireAggregationUsage(aggregations);
        var sideCollector = new AggregationSideCollector(aggregations, _readers);
        var (results, _) = SearchWithSideCollector(query, topN, sideCollector);
        if (results.TotalHits == 0) return (results, []);
        return (results, sideCollector.GetResults());
    }

    /// <summary>Executes exhaustive numeric aggregations with cooperative cancellation.</summary>
    public (TopDocs Results, AggregationResult[] Aggregations) SearchWithAggregations(
        Query query,
        int topN,
        AggregationRequest[] aggregations,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregations);
        if (aggregations.Length == 0)
            return (Search(query, topN, cancellationToken), []);

        RequireAggregationUsage(aggregations);
        var sideCollector = new AggregationSideCollector(aggregations, _readers, cancellationToken);
        var (results, _) = SearchWithSideCollector(query, topN, sideCollector);
        return results.TotalHits == 0 ? (results, []) : (results, sideCollector.GetResults());
    }

    /// <summary>Executes numeric and spatial aggregations in one matching-document traversal.</summary>
    public (TopDocs Results, IReadOnlyList<ISearchAggregationResult> Aggregations) SearchWithAggregations(
        Query query,
        int topN,
        IReadOnlyList<ISearchAggregationRequest> aggregations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aggregations);
        RequireAggregationUsage(aggregations);
        var sideCollector = new HeterogeneousAggregationSideCollector(aggregations, _readers, cancellationToken);
        var (results, _) = SearchWithSideCollector(query, topN, sideCollector);
        return (results, sideCollector.GetResults(cancellationToken));
    }

    /// <summary>Numeric aggregations read numeric doc values, which Sort or Facet declares.</summary>
    private void RequireAggregationUsage(IEnumerable<ISearchAggregationRequest> aggregations)
    {
        foreach (var aggregation in aggregations)
        {
            if (aggregation is AggregationRequest numeric)
                FieldUsageGuard.Require(_readers, numeric.Field, FieldUsage.Sort | FieldUsage.Facet, "aggregate");
        }
    }

    #endregion

    #region Result Collapsing

    /// <summary>
    /// Executes a search and collapses results so only the best document per unique field value is returned.
    /// Uses SortedDocValues for the collapse field.
    /// </summary>
    public TopDocs SearchWithCollapse(Query query, int topN, CollapseField collapse)
    {
        ArgumentNullException.ThrowIfNull(collapse);
        FieldUsageGuard.Require(_readers, collapse.FieldName, FieldUsage.Sort, "collapse");
        var sideCollector = new CollapseSideCollector(collapse, topN);
        var (results, _) = SearchWithSideCollector(query, topN: 0, sideCollector);
        if (results.TotalHits == 0) return TopDocs.Empty;
        return sideCollector.ToTopDocs();
    }

    private static string? ResolveCollapseValue(Index.Segment.SegmentReader reader, string fieldName, int localDocId)
    {
        if (reader.TryGetSortedDocValue(fieldName, localDocId, out string value))
            return value;

        if (reader.TryGetSortedSetView(fieldName, localDocId, out var setValues) && setValues.Count > 0)
            return setValues[0];

        if (reader.TryGetBinaryView(fieldName, localDocId, out var binaryValues) && binaryValues.Count > 0)
            return System.Text.Encoding.UTF8.GetString(binaryValues[0]);

        return null;
    }

    private int ResolveReaderIndex(int globalDocId)
    {
        for (int i = _docBases.Length - 1; i >= 0; i--)
        {
            if (globalDocId >= _docBases[i])
                return i;
        }
        return 0;
    }

    #endregion

    #region MoreLikeThis

    /// <summary>Extracts candidates using exact global DF, in ascending score order.</summary>
    internal (string Field, string Term, float Score)[] ExtractMoreLikeThisTerms(MoreLikeThisQuery mlt)
        => ExtractMoreLikeThisTerms(mlt, mlt.DocId, _totalDocCount, GetMoreLikeThisDocFreq);

    /// <summary>Extracts candidates from one of this index's documents, with the counts of every index searched.</summary>
    internal (string Field, string Term, float Score)[] ExtractMoreLikeThisTerms(
        MoreLikeThisQuery mlt, int docId, int totalDocCount, Func<string, int> getDocFreq)
    {
        var p = mlt.Parameters;
        int readerIdx = ResolveReaderIndex(docId);
        var reader = _readers[readerIdx];
        int localDocId = docId - _docBases[readerIdx];

        // Bounded min-heap (priority = score). We keep the smallest score at the
        // top so we can evict the weakest candidate when the heap exceeds MaxQueryTerms.
        int capacity = p.MaxQueryTerms;
        var heap = new PriorityQueue<(float Score, string Field, string Term), float>(Math.Min(capacity, 256));

        // Reusable buffer for stack-like qualified term construction (avoids per-term string alloc).
        char[]? qtRented = null;
        int qtBufCap = 256;
        try
        {
            foreach (var field in mlt.Fields)
            {
                var tv = reader.GetTermVectors(localDocId);
                if (tv is null || !tv.TryGetValue(field, out var entries)) continue;

                int fieldLen = field.Length;
                foreach (var entry in entries)
                {
                    if (entry.Term.Length < p.MinWordLength) continue;
                    if (entry.Freq < p.MinTermFreq) continue;

                    float tf = entry.Freq;

                    // Build qualified term "field\0term" into reusable buffer.
                    int qtLen = fieldLen + 1 + entry.Term.Length;
                    if (qtLen > qtBufCap)
                    {
                        if (qtRented is not null) System.Buffers.ArrayPool<char>.Shared.Return(qtRented);
                        qtBufCap = qtLen;
                        qtRented = System.Buffers.ArrayPool<char>.Shared.Rent(qtBufCap);
                    }
                    char[] buf = qtRented ??= System.Buffers.ArrayPool<char>.Shared.Rent(qtBufCap);
                    field.AsSpan().CopyTo(buf);
                    buf[fieldLen] = '\0';
                    entry.Term.AsSpan().CopyTo(buf.AsSpan(fieldLen + 1));
                    string qtStr = new string(buf, 0, qtLen);
                    int docFreq = getDocFreq(qtStr);
                    if (docFreq < p.MinDocFreq || docFreq > p.MaxDocFreq) continue;

                    float idf = MathF.Log((float)totalDocCount / (docFreq + 1));
                    float score = tf * idf;
                    EnqueueCandidate(heap, capacity, score, field, entry.Term);
                }
            }
        }
        finally
        {
            if (qtRented is not null) System.Buffers.ArrayPool<char>.Shared.Return(qtRented);
        }

        if (heap.Count == 0)
            return [];

        // Dequeue into a list (ascending score order; we'll iterate in reverse).
        int termCount = heap.Count;
        var candidates = new List<(float Score, string Field, string Term)>(termCount);
        // Ensure we have capacity to hold all entries temporarily when dequeuing.
        while (heap.TryDequeue(out var c, out _))
            candidates.Add(c);

        var terms = new (string Field, string Term, float Score)[candidates.Count];
        for (int i = 0; i < terms.Length; i++)
            terms[i] = (candidates[i].Field, candidates[i].Term, candidates[i].Score);
        return terms;
    }

    #endregion

    #region Side collectors

    private (TopDocs Results, ISideCollector? Side) SearchWithSideCollector(
        Query query, int topN, ISideCollector? sideCollector)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sideCollector);
        ValidateQueryComposition(query);
        return (SearchCore(query, Math.Max(0, NormaliseTopN(topN)), sideCollector), sideCollector);
    }

    #endregion
}
