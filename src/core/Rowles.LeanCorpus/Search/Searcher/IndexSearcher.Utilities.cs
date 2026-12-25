using System.Collections.Concurrent;
using System.Threading;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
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

    /// <summary>
    /// Explains the score computation for a specific document and query.
    /// Returns null if the document does not match the query.
    /// </summary>
    public Explanation? Explain(TermQuery query, int globalDocId)
    {
        // Find the segment containing this doc
        int readerIndex = -1;
        for (int i = 0; i < _docBases.Length; i++)
        {
            int nextBase = i + 1 < _docBases.Length ? _docBases[i + 1] : _totalDocCount;
            if (globalDocId >= _docBases[i] && globalDocId < nextBase)
            {
                readerIndex = i;
                break;
            }
        }
        if (readerIndex < 0) return null;

        var reader = _readers[readerIndex];
        using var segmentLease = reader.AcquireQueryLease();
        int localDocId = globalDocId - _docBases[readerIndex];

        if (!reader.IsLive(localDocId)) return null;

        var qt = query.CachedQualifiedTerm ??= string.Concat(query.Field, "\x00", query.Term);
        using var postings = reader.GetPostingsEnum(qt);
        if (postings.IsExhausted) return null;

        // Find the doc in the postings
        if (!postings.Advance(localDocId) || postings.DocId != localDocId)
            return null;

        int tf = postings.Freq;
        int docLength = reader.GetFieldLength(localDocId, query.Field);
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);

        // Compute global DF
        int globalDF = 0;
        foreach (var r in _readers)
        {
            using var p = r.GetPostingsEnum(qt);
            globalDF += p.DocFreq;
        }

        float idf = Bm25Scorer.Idf(_totalDocCount, globalDF);
        long collectionFreq = RequiresCollectionStatistics(query.Field)
            ? GetGlobalCollectionFreq(qt)
            : 0;
        var (f1, f2, f3) = ComputeTermFactors(globalDF, avgDocLength, collectionFreq, query.Field);
        float score = ScoreTerm(f1, f2, f3, tf, docLength, query.Field);
        if (query.Boost != 1.0f) score *= query.Boost;
        float indexBoost = reader.GetFieldBoost(localDocId, query.Field);
        if (indexBoost != 1.0f) score *= indexBoost;

        return new Explanation
        {
            Score = score,
            Description = $"BM25 score for term '{query.Term}' in field '{query.Field}'",
            Details =
            [
                new Explanation { Score = idf, Description = $"idf(docFreq={globalDF}, docCount={_totalDocCount})" },
                new Explanation { Score = tf, Description = $"termFreq={tf}" },
                new Explanation { Score = docLength, Description = $"fieldLength={docLength}" },
                new Explanation { Score = avgDocLength, Description = $"avgFieldLength={avgDocLength:F2}" },
                new Explanation { Score = query.Boost, Description = $"queryBoost={query.Boost}" },
                new Explanation { Score = indexBoost, Description = $"indexBoost={indexBoost}" },
                ..(reader.Info.HasPositionContract ? Array.Empty<Explanation>() :
                    [new Explanation { Score = 0, Description = $"{IndexCheckIssueCodes.PositionContractNotRecorded}: {PositionContractCompatibility.CreateIssue(reader.Info.SegmentId).Message}" }])
            ]
        };
    }

    /// <summary>
    /// Explains the score and execution strategy for a <see cref="VectorQuery"/> against a specific document.
    /// Surfaces the chosen ANN strategy (flat scan, HNSW two-phase, brute-force filter,
    /// HNSW pre-filter, HNSW post-filter), the configured <c>ef</c>, and shortlist size.
    /// Returns null if the document does not exist or has no vector for the query field. A document
    /// outside the query's selected <see cref="VectorQuery.TopK"/> set returns a zero-score non-match
    /// explanation naming the cap, matching search results.
    /// </summary>
    /// <remarks>
    /// Deciding membership selects the query's whole <see cref="VectorQuery.TopK"/> set, so each call
    /// costs about as much as running the query. To explain many hits, prefer explaining only the
    /// documents of interest.
    /// </remarks>
    public Explanation? Explain(VectorQuery query, int globalDocId)
    {
        ArgumentNullException.ThrowIfNull(query);

        int readerIndex = ResolveReaderIndex(globalDocId);
        if (readerIndex < 0 || readerIndex >= _readers.Count) return null;

        var reader = _readers[readerIndex];
        using var segmentLease = reader.AcquireQueryLease();
        int localDocId = globalDocId - _docBases[readerIndex];

        if (!reader.IsLive(localDocId)) return null;
        if (!reader.HasVectors) return null;

        var fieldInfo = reader.Info.VectorFields.FirstOrDefault(field => field.FieldName == query.Field);
        if (fieldInfo is not null)
            ValidateVectorQueryDimension(query, fieldInfo.Dimension);

        var docVector = reader.GetVector(query.Field, localDocId);
        if (docVector is null || docVector.Length == 0) return null;

        // Explain the same selected set that search returns (ADR049). Explanation is diagnostic,
        // so its preparation does not record search metrics.
        bool selected;
        var capture = new VectorRouteCapture(query);
        using (PushFuzzyQueryExecutionContext())
        {
            ValidateQueryComposition(query);
            bool previous = t_suppressVectorSearchMetrics;
            var previousCapture = t_vectorRouteCapture;
            t_suppressVectorSearchMetrics = true;
            t_vectorRouteCapture = capture;
            try
            {
                selected = GetPreparedVectorQuery(query).TryGetScore(globalDocId, out _);
            }
            finally
            {
                t_suppressVectorSearchMetrics = previous;
                t_vectorRouteCapture = previousCapture;
            }
        }
        Diagnostics.VectorSearchRoute? route = capture.Routes.TryGetValue(reader, out var captured) ? captured : null;

        float similarity = VectorQuery.CosineSimilarity(query.QueryVector, docVector);
        similarity = ApplyVectorQueryBoost(query, similarity);
        float indexBoost = reader.GetFieldBoost(localDocId, query.Field);
        if (indexBoost != 1.0f)
            similarity *= indexBoost;

        VectorQuantisation quantisation = fieldInfo?.Quantisation ?? VectorQuantisation.None;
        bool usesHistoricalBbqGraph = quantisation == VectorQuantisation.BBQ;
        bool retiredGraphIgnored = fieldInfo?.HasHnsw == true && !usesHistoricalBbqGraph;
        var graph = usesHistoricalBbqGraph ? reader.GetHnswGraph(query.Field) : null;
        bool hasGraph = graph is not null && graph.NodeCount > 0;
        int availableCandidates = hasGraph ? graph!.NodeCount : reader.MaxDoc;
        int shortlistSize = query.GetShortlistSize(availableCandidates, reader.UsesBbqOsq(query.Field));

        string strategy;
        var details = new List<Explanation>();

        if (query.Filter is not null)
        {
            // Mirror ExecuteVectorQuery's selectivity branching to report the chosen strategy.
            var filterBitmap = ExecuteFilterToBitmap(query.Filter, reader, []);
            int matched = filterBitmap.Cardinality;
            int liveCount = reader.MaxDoc;
            double selectivity = liveCount > 0 ? (double)matched / liveCount : 1.0;

            if (route is { } filteredRoute && fieldInfo?.HasGraph == true)
                strategy = VectorGraphStrategy(filteredRoute, withFilter: true);
            else if (!hasGraph)
                strategy = ExactVectorStrategy(quantisation, retiredGraphIgnored, withFilter: true);
            else if (matched < 64 || selectivity < 0.005)
                strategy = "brute-force on filter (highly selective)";
            else if (selectivity < 0.05)
                strategy = "HNSW pre-filter (allow-list)";
            else
                strategy = "HNSW post-filter with retry";

            details.Add(new Explanation
            {
                Score = matched,
                Description = $"filter matched {matched} docs (selectivity={selectivity:P2})"
            });
        }
        else
        {
            strategy = route is { } unfilteredRoute && fieldInfo?.HasGraph == true
                ? VectorGraphStrategy(unfilteredRoute, withFilter: false)
                : hasGraph
                    ? "HNSW two-phase"
                    : ExactVectorStrategy(quantisation, retiredGraphIgnored, withFilter: false);
        }

        if (route is { } recordedRoute)
            details.Add(new Explanation { Score = 0f, Description = $"vectorSearchRoute={recordedRoute}" });

        details.Add(new Explanation { Score = query.EfSearch, Description = $"efSearch={query.EfSearch}" });
        details.Add(new Explanation { Score = shortlistSize, Description = $"shortlistSize={shortlistSize} (topK*oversampling)" });
        if (hasGraph)
            details.Add(new Explanation { Score = graph!.NodeCount, Description = $"hnswNodeCount={graph.NodeCount}" });
        if (retiredGraphIgnored)
            details.Add(new Explanation
            {
                Score = 0f,
                Description = "An existing HNSW graph was ignored because graph search is retired; persisted vectors were scanned exactly."
            });
        if (query.Boost != 1.0f)
            details.Add(new Explanation { Score = query.Boost, Description = $"queryBoost={query.Boost}" });
        details.Add(new Explanation { Score = indexBoost, Description = $"indexBoost={indexBoost}" });

        if (!selected)
        {
            return new Explanation
            {
                Score = 0f,
                Description = $"no match: document is not among the query's TopK={query.TopK} selected nearest neighbours " +
                              $"(cosine similarity {similarity} for field '{query.Field}'; strategy: {strategy})",
                Details = details.ToArray()
            };
        }

        return new Explanation
        {
            Score = similarity,
            Description = $"cosine similarity for field '{query.Field}'; strategy: {strategy}",
            Details = details.ToArray()
        };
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

    /// <summary>
    /// Returns the top-N terms with the given prefix for auto-complete / suggest,
    /// ranked by global document frequency descending.
    /// </summary>
    /// <param name="prefix">Term prefix to complete (e.g. "hel" → "hello", "help").</param>
    /// <param name="field">Field to scan.</param>
    /// <param name="topN">Maximum number of suggestions to return.</param>
    public IReadOnlyList<(string Term, int DocFreq)> Suggest(string prefix, string field, int topN)
        => SuggestCore(prefix, field, topN, allowedDocIds: null);

    /// <summary>
    /// Analyses the input and returns prefix completions, optionally restricted to
    /// documents matching a context query.
    /// </summary>
    public IReadOnlyList<(string Term, int DocFreq)> Suggest(
        string input,
        string field,
        int topN,
        IAnalyser analyser,
        Query? contextFilter = null)
    {
        ArgumentNullException.ThrowIfNull(analyser);
        var tokens = AnalyseSuggestionInput(input, analyser);
        if (tokens.Count == 0)
            return [];

        HashSet<int>? allowedDocIds = null;
        if (contextFilter is not null)
        {
            var contextResults = Search(contextFilter, int.MaxValue);
            allowedDocIds = new HashSet<int>(contextResults.ScoreDocs.Length);
            foreach (var scoreDoc in contextResults.ScoreDocs)
                allowedDocIds.Add(scoreDoc.DocId);
            if (allowedDocIds.Count == 0)
                return [];
        }

        return SuggestCore(tokens[^1], field, topN, allowedDocIds);
    }

    /// <summary>Returns phrase-context completions for analysed free text.</summary>
    public IReadOnlyList<(string Term, int DocFreq)> SuggestNext(
        string input,
        string field,
        int topN,
        IAnalyser analyser)
    {
        ArgumentNullException.ThrowIfNull(analyser);
        if (topN <= 0)
            return [];

        var tokens = AnalyseSuggestionInput(input, analyser);
        if (tokens.Count == 0)
            return [];

        bool startsNewTerm = input.Length > 0 && char.IsWhiteSpace(input[^1]);
        string prefix = startsNewTerm ? string.Empty : tokens[^1];
        int contextCount = startsNewTerm ? tokens.Count : tokens.Count - 1;
        var candidates = SuggestCore(prefix, field, (int)Math.Clamp(topN * 8L, 64, int.MaxValue), allowedDocIds: null);
        if (contextCount == 0)
        {
            if (candidates.Count <= topN)
                return candidates;
            var prefixResults = new (string Term, int DocFreq)[topN];
            for (int i = 0; i < topN; i++)
                prefixResults[i] = candidates[i];
            return prefixResults;
        }

        var ranked = new List<(string Term, int DocFreq)>(candidates.Count);
        var phraseTerms = new string[contextCount + 1];
        for (int i = 0; i < contextCount; i++)
            phraseTerms[i] = tokens[i];

        foreach (var candidate in candidates)
        {
            phraseTerms[^1] = candidate.Term;
            int phraseHits = Count(new PhraseQuery(field, phraseTerms.ToArray()));
            if (phraseHits > 0)
                ranked.Add((candidate.Term, phraseHits));
        }

        ranked.Sort(static (left, right) =>
        {
            int frequency = right.DocFreq.CompareTo(left.DocFreq);
            return frequency != 0
                ? frequency
                : string.CompareOrdinal(left.Term, right.Term);
        });
        if (ranked.Count > topN)
            ranked.RemoveRange(topN, ranked.Count - topN);
        return ranked;
    }

    private IReadOnlyList<(string Term, int DocFreq)> SuggestCore(
        string prefix,
        string field,
        int topN,
        HashSet<int>? allowedDocIds)
    {
        if (topN <= 0 || _readers.Count == 0)
            return [];

        var qualifiedPrefix = $"{field}\x00{prefix}";
        // Accumulate (term → total docFreq) across all segments
        var termFreqs = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var reader in _readers)
        {
            var matchingTerms = reader.GetTermsWithPrefix(qualifiedPrefix);
            foreach (var (qualifiedTerm, _) in matchingTerms)
            {
                using var postings = reader.GetPostingsEnum(qualifiedTerm);
                if (postings.IsExhausted) continue;
                var bare = qualifiedTerm.AsSpan(field.Length + 1).ToString();
                int frequency = postings.DocFreq;
                if (allowedDocIds is not null || reader.HasDeletions)
                {
                    frequency = 0;
                    while (postings.MoveNextUnchecked(out int docId, out _))
                    {
                        if (reader.IsLive(docId)
                            && (allowedDocIds is null || allowedDocIds.Contains(reader.DocBase + docId)))
                        {
                            frequency++;
                        }
                    }
                    if (frequency == 0)
                        continue;
                }
                termFreqs.TryGetValue(bare, out int existing);
                termFreqs[bare] = existing + frequency;
            }
        }

        if (termFreqs.Count == 0) return [];

        // Manual sort + range avoids LINQ OrderByDescending().Take() allocation
        var result = new List<(string, int)>(termFreqs.Count);
        foreach (var kv in termFreqs)
            result.Add((kv.Key, kv.Value));
        result.Sort(static (a, b) =>
        {
            int frequency = b.Item2.CompareTo(a.Item2);
            return frequency != 0 ? frequency : string.CompareOrdinal(a.Item1, b.Item1);
        });
        if (result.Count > topN)
            result.RemoveRange(topN, result.Count - topN);
        return result;
    }

    private static List<string> AnalyseSuggestionInput(string input, IAnalyser analyser)
    {
        var tokens = new List<string>();
        analyser.Analyse(input.AsSpan(), new SuggestionTokenSink(tokens));
        return tokens;
    }

    private sealed class SuggestionTokenSink(List<string> tokens) : ISpanTokenSink
    {
        public void Add(
            ReadOnlySpan<char> text,
            int startOffset,
            int endOffset,
            string type = Token.DefaultType,
            int positionIncrement = 1,
            byte[]? payload = null)
            => tokens.Add(text.ToString());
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

    // --- Aggregations ---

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

    // --- Result Collapsing ---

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

    // --- MoreLikeThis ---

    /// <summary>
    /// Convenience API: finds documents similar to the given document.
    /// Extracts significant terms from term vectors and re-queries the index.
    /// </summary>
    public TopDocs MoreLikeThis(int docId, string[] fields, int topN,
        MoreLikeThisParameters? parameters = null)
    {
        return Search(new MoreLikeThisQuery(docId, fields, parameters), topN);
    }

    internal TopDocs ExecuteMoreLikeThis(MoreLikeThisQuery mlt, int topN, ISideCollector? sideCollector = null)
    {
        var p = mlt.Parameters;

        // The cache holds term extraction only; the query is always built by one routine, so a
        // warm search runs exactly the query a cold search would.
        var cacheKey = CreateMltCacheKey(mlt);
        if (_mltCache is null || !_mltCache.TryGetValue(cacheKey, out var terms))
        {
            terms = ExtractMoreLikeThisTerms(mlt);
            if (terms.Length == 0)
                return TopDocs.Empty;
            StoreMoreLikeThisTerms(cacheKey, terms);
        }

        var query = BuildMoreLikeThisQuery(terms, p.BoostByScore);
        query.Boost = mlt.Boost;
        return SearchMoreLikeThis(query, mlt.DocId, topN, sideCollector);
    }

    /// <summary>Gets the cached term extraction for <paramref name="mlt"/>, if any. For tests.</summary>
    internal bool TryGetCachedMoreLikeThisTerms(
        MoreLikeThisQuery mlt,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out (string Field, string Term, float Score)[]? terms)
    {
        terms = null;
        return _mltCache is { } cache && cache.TryGetValue(CreateMltCacheKey(mlt), out terms);
    }

    /// <summary>Extracts candidates using exact global DF, in ascending score order.</summary>
    internal (string Field, string Term, float Score)[] ExtractMoreLikeThisTerms(MoreLikeThisQuery mlt)
    {
        var p = mlt.Parameters;
        int readerIdx = ResolveReaderIndex(mlt.DocId);
        var reader = _readers[readerIdx];
        int localDocId = mlt.DocId - _docBases[readerIdx];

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
                    int docFreq = GetMoreLikeThisDocFreq(qtStr);
                    if (docFreq < p.MinDocFreq || docFreq > p.MaxDocFreq) continue;

                    float idf = MathF.Log((float)_totalDocCount / (docFreq + 1));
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

    private int GetMoreLikeThisDocFreq(string qualifiedTerm)
        => qualifiedTerm.Length > MltDocFreqCacheMaximumTermLength
            ? ComputeMoreLikeThisDocFreq(qualifiedTerm)
            : _mltDocFreqCache.GetOrAdd(qualifiedTerm, this, static (term, searcher) =>
                searcher.ComputeMoreLikeThisDocFreq(term));

    private int ComputeMoreLikeThisDocFreq(string qualifiedTerm)
    {
        int total = 0;
        foreach (var reader in _readers)
            total += reader.GetDocFreqByQualified(qualifiedTerm);
        return total;
    }

    private static MltCacheKey CreateMltCacheKey(MoreLikeThisQuery mlt)
    {
        var p = mlt.Parameters;
        // Field names cannot contain NUL (it separates qualified terms), so the join is unambiguous.
        return new MltCacheKey(
            mlt.DocId, string.Join('\0', mlt.Fields), p.MaxQueryTerms, p.MinTermFreq, p.MinDocFreq, p.MaxDocFreq, p.MinWordLength);
    }

    private void StoreMoreLikeThisTerms(MltCacheKey cacheKey, (string Field, string Term, float Score)[] terms)
    {
        _mltCache ??= new ConcurrentDictionary<MltCacheKey, (string, string, float)[]>();
        _mltCache[cacheKey] = terms;
        if (Interlocked.Increment(ref _mltCacheCount) >= MltCacheSoftCap)
        {
            Interlocked.Exchange(ref _mltCache,
                new ConcurrentDictionary<MltCacheKey, (string, string, float)[]>());
            Interlocked.Exchange(ref _mltCacheCount, 0);
        }
    }

    /// <summary>
    /// Builds the MoreLikeThis query from extracted terms in ascending score order: one SHOULD
    /// clause per term, highest score first, boosted relative to the best term when
    /// <paramref name="boostByScore"/> is set.
    /// </summary>
    private static BooleanQuery BuildMoreLikeThisQuery((string Field, string Term, float Score)[] terms, bool boostByScore)
    {
        var builder = new BooleanQuery.Builder();
        float maxScore = terms[^1].Score;
        for (int i = terms.Length - 1; i >= 0; i--)
        {
            var (field, term, score) = terms[i];
            var termQuery = new TermQuery(field, term);
            if (boostByScore && maxScore > 0)
                termQuery.Boost = score / maxScore;
            builder.Add(termQuery, Occur.Should);
        }

        return builder.Build();
    }

    /// <summary>Runs the MoreLikeThis query and removes the source document from the results.</summary>
    private TopDocs SearchMoreLikeThis(BooleanQuery query, int sourceDocId, int topN, ISideCollector? sideCollector)
    {
        // Count the source match independently of the competitive heap. The exhaustive side
        // collector also prevents WAND from skipping matches needed for an exact TotalHits.
        var excluding = new ExcludingSideCollector(sideCollector, sourceDocId);
        int candidates = topN < _totalDocCount ? topN + 1 : topN;
        var results = SearchCore(query, candidates, excluding);

        // Exclude the source document from results.
        var scoreDocs = results.ScoreDocs;
        int sourceIdx = -1;
        for (int i = 0; i < scoreDocs.Length; i++)
        {
            if (scoreDocs[i].DocId == sourceDocId)
            {
                sourceIdx = i;
                break;
            }
        }

        int resultCount = Math.Min(topN, scoreDocs.Length - (sourceIdx >= 0 ? 1 : 0));
        var filtered = new ScoreDoc[resultCount];
        for (int input = 0, output = 0; input < scoreDocs.Length && output < resultCount; input++)
        {
            if (input != sourceIdx)
                filtered[output++] = scoreDocs[input];
        }

        return new TopDocs(results.TotalHits - (excluding.SourceMatched ? 1 : 0), filtered, results.IsPartial);
    }

    /// <summary>Enqueues a candidate into a bounded min-heap, evicting the
    /// lowest-scoring entry when capacity is exceeded.</summary>
    private static void EnqueueCandidate(
        PriorityQueue<(float Score, string Field, string Term), float> heap,
        int capacity, float score, string field, string term)
    {
        if (heap.Count < capacity)
        {
            heap.Enqueue((score, field, term), score);
        }
        else if (score > heap.Peek().Score)
        {
            heap.Dequeue();
            heap.Enqueue((score, field, term), score);
        }
    }

    // --- Side collectors (Phase 1a) ---

    private sealed class AggregationSideCollector : ISideCollector
    {
        private readonly NumericAggregationCollector _collector;

        private readonly CancellationToken _cancellationToken;

        public AggregationSideCollector(
            AggregationRequest[] requests,
            IReadOnlyList<Index.Segment.SegmentReader> readers,
            CancellationToken cancellationToken = default)
        {
            _collector = NumericAggregator.CreateCollector(requests, readers);
            _cancellationToken = cancellationToken;
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _collector.Collect(reader, localDocId);
        }

        public AggregationResult[] GetResults() => _collector.Finish(_cancellationToken);
    }

    private sealed class HeterogeneousAggregationSideCollector : ISideCollector
    {
        private readonly NumericAggregationCollector? _numericCollector;
        private readonly int[] _numericResultIndexes;
        private readonly ISpatialAggregationState[] _spatialStates;
        private readonly SpatialDocumentValues _spatialDocument = new();
        private readonly int[] _spatialResultIndexes;
        private readonly int _resultCount;
        private readonly CancellationToken _cancellationToken;

        internal HeterogeneousAggregationSideCollector(
            IReadOnlyList<ISearchAggregationRequest> requests,
            IReadOnlyList<Index.Segment.SegmentReader> readers,
            CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            _resultCount = requests.Count;
            var names = new HashSet<string>(StringComparer.Ordinal);
            var numericRequests = new List<AggregationRequest>();
            var numericIndexes = new List<int>();
            var spatialStates = new List<ISpatialAggregationState>();
            var spatialIndexes = new List<int>();
            var validatedFields = new HashSet<(string Field, bool AllowShapes)>();

            for (int i = 0; i < requests.Count; i++)
            {
                ISearchAggregationRequest request = requests[i]
                    ?? throw new ArgumentException("Aggregation requests must not contain null values.", nameof(requests));
                string name = SpatialAggregationRequestValidation.ValidateName(request.Name, nameof(requests));
                FieldNameValidator.Validate(request.Field, nameof(requests));
                if (!names.Add(name))
                    throw new ArgumentException($"Aggregation name '{name}' is repeated.", nameof(requests));

                switch (request)
                {
                    case AggregationRequest numeric:
                        numeric.Validate();
                        numericRequests.Add(numeric);
                        numericIndexes.Add(i);
                        break;
                    case GeoDistanceAggregationRequest distance:
                        ValidateField(distance.Field, allowShapes: false);
                        spatialStates.Add(new GeoDistanceAggregationState(distance));
                        spatialIndexes.Add(i);
                        break;
                    case GeoCentroidAggregationRequest centroid:
                        ValidateField(centroid.Field, allowShapes: true);
                        spatialStates.Add(new GeoCentroidAggregationState(centroid));
                        spatialIndexes.Add(i);
                        break;
                    case GeoBoundsAggregationRequest bounds:
                        ValidateField(bounds.Field, allowShapes: true);
                        spatialStates.Add(new GeoBoundsAggregationState(bounds));
                        spatialIndexes.Add(i);
                        break;
                    default:
                        throw new ArgumentException(
                            $"Aggregation request type '{request.GetType().FullName}' is not supported by this searcher.",
                            nameof(requests));
                }
            }

            _numericCollector = numericRequests.Count == 0
                ? null
                : NumericAggregator.CreateCollector(numericRequests.ToArray(), readers);
            _numericResultIndexes = numericIndexes.ToArray();
            _spatialStates = spatialStates.ToArray();
            _spatialResultIndexes = spatialIndexes.ToArray();

            void ValidateField(string field, bool allowShapes)
            {
                if (validatedFields.Add((field, allowShapes)))
                    SpatialAggregationValidation.ValidateGeoField(field, readers, allowShapes);
            }
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _numericCollector?.Collect(reader, localDocId);
            if (_spatialStates.Length == 0)
                return;

            // Every spatial state reads the document through one shared, decode-once view.
            _spatialDocument.MoveTo(reader, localDocId);
            for (int i = 0; i < _spatialStates.Length; i++)
                _spatialStates[i].Collect(_spatialDocument);
        }

        internal IReadOnlyList<ISearchAggregationResult> GetResults(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ISearchAggregationResult[] results = new ISearchAggregationResult[_resultCount];
            if (_numericCollector is not null)
            {
                AggregationResult[] numericResults = _numericCollector.Finish(cancellationToken);
                for (int i = 0; i < numericResults.Length; i++)
                    results[_numericResultIndexes[i]] = numericResults[i];
            }

            for (int i = 0; i < _spatialStates.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results[_spatialResultIndexes[i]] = _spatialStates[i].Finish();
            }
            return Array.AsReadOnly(results);
        }
    }

    private sealed class ExcludingSideCollector(ISideCollector? inner, int excludedGlobalDocId) : ISideCollector
    {
        public bool SourceMatched { get; private set; }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            if (globalDocId == excludedGlobalDocId)
                SourceMatched = true;
            else
                inner?.Collect(globalDocId, score, reader, localDocId);
        }
    }

    private (TopDocs Results, ISideCollector? Side) SearchWithSideCollector(
        Query query, int topN, ISideCollector? sideCollector)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sideCollector);
        ValidateQueryComposition(query);
        return (SearchCore(query, Math.Max(0, NormaliseTopN(topN)), sideCollector), sideCollector);
    }

    private sealed class CollapseSideCollector : ISideCollector
    {
        private readonly CollapseField _collapse;
        private readonly int _topN;
        private readonly Dictionary<string, ScoreDoc> _bestPerGroup = new(StringComparer.Ordinal);
        private ScoreDoc? _bestWithoutValue;

        public CollapseSideCollector(CollapseField collapse, int topN)
        {
            _collapse = collapse;
            _topN = topN;
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            string? groupValue = ResolveCollapseValue(reader, _collapse.FieldName, localDocId);
            ScoreDoc? existing = groupValue is null ? _bestWithoutValue : _bestPerGroup.TryGetValue(groupValue, out var best) ? best : null;
            bool replace = existing is not { } current
                || (_collapse.Mode == CollapseMode.TopScore ? score > current.Score : score < current.Score);
            if (!replace)
                return;

            if (groupValue is null)
                _bestWithoutValue = new ScoreDoc(globalDocId, score);
            else
                _bestPerGroup[groupValue] = new ScoreDoc(globalDocId, score);
        }

        public TopDocs ToTopDocs()
        {
            ScoreDoc[] groups = _bestWithoutValue is { } withoutValue ? [.. _bestPerGroup.Values, withoutValue] : [.. _bestPerGroup.Values];
            return new TopDocs(groups.Length, [.. groups.OrderByDescending(static hit => hit.Score).ThenBy(static hit => hit.DocId).Take(_topN)]);
        }
    }

    private sealed class DrillSidewaysSideCollector : ISideCollector
    {
        private readonly IFacetRequest[] _requests;
        private readonly SelectionGroup[] _selectionGroups;
        private readonly FacetsSideCollector? _allMatching;
        private readonly List<int> _unselectedIndexes = [];
        private readonly Dictionary<string, (FacetsSideCollector Collector, List<int> Indexes)> _selected = new(StringComparer.Ordinal);
        private readonly CancellationToken _cancellationToken;

        public DrillSidewaysSideCollector(DrillDownQuery query, IReadOnlyList<IFacetRequest> requests,
            IReadOnlyList<Index.Segment.SegmentReader> readers, int maxExactFacetBuckets,
            CancellationToken cancellationToken)
        {
            _requests = requests.ToArray();
            _cancellationToken = cancellationToken;
            _selectionGroups = query.Selections
                .GroupBy(static selection => selection.Field, StringComparer.Ordinal)
                .Select(static group => new SelectionGroup(
                    group.Key,
                    group.Select(static selection => selection.IndexedValue)))
                .ToArray();
            var selectedFields = _selectionGroups
                .Select(static group => group.Field)
                .ToHashSet(StringComparer.Ordinal);
            var unselected = new List<IFacetRequest>();
            for (int i = 0; i < _requests.Length; i++)
            {
                if (!selectedFields.Contains(_requests[i].Field))
                {
                    unselected.Add(_requests[i]);
                    _unselectedIndexes.Add(i);
                }
            }
            _allMatching = unselected.Count == 0 ? null : new FacetsSideCollector(unselected, readers, maxExactFacetBuckets, cancellationToken);
            foreach (var field in selectedFields)
            {
                var indexes = new List<int>();
                var grouped = new List<IFacetRequest>();
                for (int i = 0; i < _requests.Length; i++)
                    if (_requests[i].Field == field) { indexes.Add(i); grouped.Add(_requests[i]); }
                    _selected.Add(field, (new FacetsSideCollector(grouped, readers, maxExactFacetBuckets, cancellationToken), indexes));
            }
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            string? failed = null;
            int failures = 0;
            foreach (var group in _selectionGroups)
            {
                if (group.Matches(reader, localDocId)) continue;
                failed = group.Field;
                failures++;
            }

            if (failures == 0)
            {
                _allMatching?.Collect(globalDocId, score, reader, localDocId);
            }

            foreach (var (field, entry) in _selected)
            {
                if (failures == 0 || (failures == 1 && field == failed))
                    entry.Collector.Collect(globalDocId, score, reader, localDocId);
            }
        }

        private sealed class SelectionGroup(string field, IEnumerable<string> indexedValues)
        {
            private readonly HashSet<string> _indexedValues = indexedValues.ToHashSet(StringComparer.Ordinal);

            public string Field { get; } = field;

            public bool Matches(Index.Segment.SegmentReader reader, int localDocId)
            {
                if (reader.TryGetSortedSetView(Field, localDocId, out var values))
                {
                    foreach (var value in values)
                    {
                        if (_indexedValues.Contains(value))
                            return true;
                    }
                    return false;
                }

                return reader.TryGetSortedDocValue(Field, localDocId, out var sortedValue)
                    && _indexedValues.Contains(sortedValue);
            }
        }

        public IReadOnlyList<FacetResult> GetFacets()
        {
            var results = new FacetResult[_requests.Length];
            if (_allMatching is not null)
            {
                var regular = _allMatching.GetResults(_cancellationToken);
                for (int i = 0; i < _unselectedIndexes.Count; i++)
                    results[_unselectedIndexes[i]] = regular[i];
            }
            foreach (var entry in _selected.Values)
            {
                var sideways = entry.Collector.GetResults(_cancellationToken);
                for (int i = 0; i < entry.Indexes.Count; i++)
                    results[entry.Indexes[i]] = sideways[i];
            }
            return results;
        }
    }

    private sealed class FacetsSideCollector : ISideCollector
    {
        private readonly IFacetRequest[] _facetRequests;
        private readonly FacetsCollector _facetsCollector;
        private readonly NumericFieldAccessor[] _numericAccessors;
        private readonly NumericSegmentAccessor[] _numericSegmentAccessors;
        private readonly NumericRangeExecutionPlan?[] _numericRangePlans;
        private readonly Int64RangeExecutionPlan?[] _int64RangePlans;
        private readonly Dictionary<string, FlatFacetOrdinalPlan> _flatOrdinalPlans = new(StringComparer.Ordinal);
        private readonly Dictionary<Index.Segment.SegmentReader, int> _readerIndexes = new(ReferenceEqualityComparer.Instance);
        private readonly CancellationToken _cancellationToken;

        public FacetsSideCollector(
            string[] facetFields,
            IReadOnlyList<Index.Segment.SegmentReader> readers,
            int maxExactFacetBuckets,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(facetFields);
            var distinctFields = facetFields.Distinct(StringComparer.Ordinal).ToArray();
            _facetRequests = distinctFields.Select(field => (IFacetRequest)new FacetRequest(field)).ToArray();
            _facetsCollector = new FacetsCollector(
                _facetRequests,
                includeEmptyResults: false,
                maxExactBuckets: maxExactFacetBuckets);
            RequireFacetUsage(_facetRequests, readers);
            _numericAccessors = ResolveNumericAccessors(_facetRequests, readers);
            _numericSegmentAccessors = new NumericSegmentAccessor[_facetRequests.Length];
            (_numericRangePlans, _int64RangePlans) = BuildRangePlans(_facetRequests);
            _cancellationToken = cancellationToken;
            InitialiseStringFacetPlans(readers);
        }

        public FacetsSideCollector(
            IReadOnlyList<IFacetRequest> facetRequests,
            IReadOnlyList<Index.Segment.SegmentReader> readers,
            int maxExactFacetBuckets,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(facetRequests);
            _facetRequests = facetRequests.ToArray();
            _facetsCollector = new FacetsCollector(facetRequests, maxExactBuckets: maxExactFacetBuckets);
            RequireFacetUsage(_facetRequests, readers);
            _numericAccessors = ResolveNumericAccessors(_facetRequests, readers);
            _numericSegmentAccessors = new NumericSegmentAccessor[_facetRequests.Length];
            (_numericRangePlans, _int64RangePlans) = BuildRangePlans(_facetRequests);
            _cancellationToken = cancellationToken;
            InitialiseStringFacetPlans(readers);
            RegisterRangeBuckets();
        }

        /// <summary>
        /// Range and date facets read numeric doc values, which Sort or Facet declares; value facets need
        /// Facet.
        /// </summary>
        private static void RequireFacetUsage(IFacetRequest[] requests, IReadOnlyList<Index.Segment.SegmentReader> readers)
        {
            foreach (var request in requests)
            {
                FieldUsage accepted = request is NumericRangeFacetRequest or Int64RangeFacetRequest
                    or DateRangeFacetRequest or DateHistogramFacetRequest
                    ? FieldUsage.Sort | FieldUsage.Facet
                    : FieldUsage.Facet;
                FieldUsageGuard.Require(readers, request.Field, accepted, "facet");
            }
        }

        private void InitialiseStringFacetPlans(IReadOnlyList<Index.Segment.SegmentReader> readers)
        {
            for (int readerIndex = 0; readerIndex < readers.Count; readerIndex++)
                _readerIndexes[readers[readerIndex]] = readerIndex;

            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var request in _facetRequests)
            {
                if (request is not (NumericRangeFacetRequest or Int64RangeFacetRequest or DateRangeFacetRequest or DateHistogramFacetRequest))
                    fields.Add(request.Field);
            }

            foreach (string field in fields)
            {
                bool hasSorted = false;
                bool hasSortedSet = false;
                bool hasSortedOnly = false;
                bool hasSortedSetOnly = false;
                bool fieldPresent = false;
                string? incompatibleSegment = null;
                foreach (var reader in readers)
                {
                    bool readerHasSorted = reader.GetSortedDocValueTermsView(field) is not null;
                    bool readerHasSortedSet = reader.GetSortedSetDocValueTermsView(field) is not null;
                    hasSorted |= readerHasSorted;
                    hasSortedSet |= readerHasSortedSet;
                    hasSortedOnly |= readerHasSorted && !readerHasSortedSet;
                    hasSortedSetOnly |= readerHasSortedSet && !readerHasSorted;
                    bool readerHasBinary = reader.HasBinaryDocValues(field);
                    bool readerHasField = reader.Info.FieldNames.Contains(field, StringComparer.Ordinal);
                    fieldPresent |= readerHasField;
                    if (!readerHasSorted && !readerHasSortedSet && (readerHasBinary || readerHasField))
                    {
                        incompatibleSegment ??= reader.Info.SegmentId;
                    }
                }

                if (hasSortedOnly && hasSortedSetOnly)
                    throw new InvalidOperationException($"Facet field '{field}' has incompatible Sorted and SortedSet DocValues representations across segments.");
                if (incompatibleSegment is not null)
                    throw new InvalidOperationException(
                        $"Facet field '{field}' requires Sorted or SortedSet DocValues; segment '{incompatibleSegment}' contains an incompatible representation.");
                if (!hasSorted && !hasSortedSet && fieldPresent)
                    throw new InvalidOperationException($"Facet field '{field}' requires Sorted or SortedSet DocValues.");

                bool sortedSet = hasSortedSet && !hasSortedOnly;
                var sourceTerms = new IReadOnlyList<string>[readers.Count];
                for (int i = 0; i < readers.Count; i++)
                {
                    sourceTerms[i] = (sortedSet
                        ? readers[i].GetSortedSetDocValueTermsView(field)
                        : readers[i].GetSortedDocValueTermsView(field)) ?? Array.Empty<string>();
                }

                var plan = new FlatFacetOrdinalPlan(field, sortedSet, OrdinalMap.Build(sourceTerms), hasSorted || hasSortedSet);
                _flatOrdinalPlans.Add(field, plan);
                for (int i = 0; i < _facetRequests.Length; i++)
                {
                    if (_facetRequests[i] is FacetRequest
                        && string.Equals(_facetRequests[i].Field, field, StringComparison.Ordinal))
                        _facetsCollector.ConfigureOrdinalFlat(i, plan.OrdinalMap);
                }
            }
        }

        private static NumericFieldAccessor[] ResolveNumericAccessors(
            IReadOnlyList<IFacetRequest> requests,
            IReadOnlyList<Index.Segment.SegmentReader> readers)
        {
            var accessors = new NumericFieldAccessor[requests.Count];
            for (int i = 0; i < requests.Count; i++)
            {
                if (requests[i] is NumericRangeFacetRequest
                    or Int64RangeFacetRequest
                    or DateRangeFacetRequest
                    or DateHistogramFacetRequest)
                {
                    accessors[i] = NumericFieldValues.ResolveFieldAccessor(requests[i].Field, readers);
                    bool fieldExists = false;
                    foreach (var reader in readers)
                    {
                        if (reader.HasNumericField(requests[i].Field))
                        {
                            fieldExists = true;
                            break;
                        }
                    }

                    if (fieldExists
                        && requests[i] is Int64RangeFacetRequest or DateRangeFacetRequest or DateHistogramFacetRequest
                        && !accessors[i].IsInt64)
                    {
                        throw new InvalidOperationException(
                            $"Facet field '{requests[i].Field}' requires Int64 DocValues for {requests[i].GetType().Name}.");
                    }
                }
            }

            return accessors;
        }

        private static (NumericRangeExecutionPlan?[] Numeric, Int64RangeExecutionPlan?[] Int64) BuildRangePlans(
            IReadOnlyList<IFacetRequest> requests)
        {
            var numeric = new NumericRangeExecutionPlan?[requests.Count];
            var int64 = new Int64RangeExecutionPlan?[requests.Count];
            for (int i = 0; i < requests.Count; i++)
            {
                switch (requests[i])
                {
                    case NumericRangeFacetRequest request:
                        numeric[i] = new NumericRangeExecutionPlan(request.Ranges);
                        break;
                    case Int64RangeFacetRequest request:
                        int64[i] = new Int64RangeExecutionPlan(request.Ranges);
                        break;
                    case DateRangeFacetRequest request:
                        int64[i] = new Int64RangeExecutionPlan(request.EncodedRanges);
                        break;
                }
            }
            return (numeric, int64);
        }

        private void RegisterRangeBuckets()
        {
            for (int i = 0; i < _facetRequests.Length; i++)
            {
                var request = _facetRequests[i];
                switch (request)
                {
                    case NumericRangeFacetRequest numeric:
                        foreach (var range in numeric.Ranges)
                            _facetsCollector.RegisterBucket(i, range.Label);
                        break;
                    case Int64RangeFacetRequest int64:
                        foreach (var range in int64.Ranges)
                            _facetsCollector.RegisterBucket(i, range.Label);
                        break;
                    case DateRangeFacetRequest date:
                        foreach (var range in date.Ranges)
                            _facetsCollector.RegisterBucket(i, range.Label);
                        break;
                }
            }
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < _facetRequests.Length; i++)
            {
                var request = _facetRequests[i];
                bool hasValue = request switch
                {
                    HierarchicalFacetRequest hierarchical =>
                        CollectHierarchy(i, hierarchical, globalDocId, reader, localDocId),
                    NumericRangeFacetRequest numeric =>
                        CollectNumericRange(i, numeric, _numericAccessors[i], globalDocId, reader, localDocId),
                    Int64RangeFacetRequest int64 =>
                        CollectInt64Range(i, int64, _numericAccessors[i], globalDocId, reader, localDocId),
                    DateRangeFacetRequest date =>
                        CollectDateRange(i, date, _numericAccessors[i], globalDocId, reader, localDocId),
                    DateHistogramFacetRequest histogram =>
                        CollectDateHistogram(i, histogram, _numericAccessors[i], globalDocId, reader, localDocId),
                    _ => CollectFlat(i, request.Field, globalDocId, reader, localDocId)
                };

                if (!hasValue)
                    _facetsCollector.CollectMissing(i, globalDocId);
            }
        }

        private bool CollectNumericRange(int requestIndex,
            NumericRangeFacetRequest request,
            NumericFieldAccessor accessor,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            if (!_numericSegmentAccessors[requestIndex].TryRead(reader, request.Field, localDocId, accessor, out var values))
                return false;

            if (values.IsInt64)
            {
                if (values.Int64Values.Count > 0)
                {
                    foreach (long value in values.Int64Values)
                        CollectNumericRangeValue(requestIndex, request, globalDocId, value);
                }
                else
                {
                    CollectNumericRangeValue(requestIndex, request, globalDocId, values.Int64Value);
                }
            }
            else if (values.DoubleValues.Count > 0)
            {
                foreach (double value in values.DoubleValues)
                    CollectNumericRangeValue(requestIndex, request, globalDocId, value);
            }
            else
            {
                CollectNumericRangeValue(requestIndex, request, globalDocId, values.DoubleValue);
            }

            return true;
        }

        private void CollectNumericRangeValue(int requestIndex,
            NumericRangeFacetRequest request,
            int globalDocId,
            long value)
        {
            int matched = _numericRangePlans[requestIndex]!.Find(value);
            if (matched >= 0)
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[matched].Label);
            else if (!_numericRangePlans[requestIndex]!.IsNonOverlapping)
            {
                int checks = 0;
                foreach (int index in _numericRangePlans[requestIndex]!.FindOverlapping(value))
                {
                    if ((checks++ & 31) == 0)
                        _cancellationToken.ThrowIfCancellationRequested();
                    _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[index].Label);
                }
            }
        }

        private void CollectNumericRangeValue(int requestIndex,
            NumericRangeFacetRequest request,
            int globalDocId,
            double value)
        {
            int matched = _numericRangePlans[requestIndex]!.Find(value);
            if (matched >= 0)
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[matched].Label);
            else if (!_numericRangePlans[requestIndex]!.IsNonOverlapping)
            {
                int checks = 0;
                foreach (int index in _numericRangePlans[requestIndex]!.FindOverlapping(value))
                {
                    if ((checks++ & 31) == 0)
                        _cancellationToken.ThrowIfCancellationRequested();
                    _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[index].Label);
                }
            }
        }

        private bool CollectInt64Range(int requestIndex,
            Int64RangeFacetRequest request,
            NumericFieldAccessor accessor,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            if (!_numericSegmentAccessors[requestIndex].TryRead(reader, request.Field, localDocId, accessor, out var values))
                return false;

            if (!values.IsInt64)
                throw new InvalidOperationException($"Int64 range facet field '{request.Field}' has an incompatible numeric representation.");

            if (values.Int64Values.Count > 0)
            {
                foreach (long value in values.Int64Values)
                    CollectInt64RangeValue(requestIndex, request, globalDocId, value);
            }
            else
            {
                CollectInt64RangeValue(requestIndex, request, globalDocId, values.Int64Value);
            }

            return true;
        }

        private void CollectInt64RangeValue(int requestIndex,
            Int64RangeFacetRequest request,
            int globalDocId,
            long value)
        {
            int matched = _int64RangePlans[requestIndex]!.Find(value);
            if (matched >= 0)
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[matched].Label);
            else if (!_int64RangePlans[requestIndex]!.IsNonOverlapping)
            {
                int checks = 0;
                foreach (int index in _int64RangePlans[requestIndex]!.FindOverlapping(value))
                {
                    if ((checks++ & 31) == 0)
                        _cancellationToken.ThrowIfCancellationRequested();
                    _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[index].Label);
                }
            }
        }

        private bool CollectDateRange(int requestIndex,
            DateRangeFacetRequest request,
            NumericFieldAccessor accessor,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            if (!_numericSegmentAccessors[requestIndex].TryRead(reader, request.Field, localDocId, accessor, out var values))
                return false;

            if (!values.IsInt64)
                throw new InvalidOperationException($"Date range facet field '{request.Field}' has an incompatible numeric representation.");

            if (values.Int64Values.Count > 0)
            {
                foreach (long value in values.Int64Values)
                    CollectDateRangeValue(requestIndex, request, globalDocId, value);
            }
            else
            {
                CollectDateRangeValue(requestIndex, request, globalDocId, values.Int64Value);
            }

            return true;
        }

        private void CollectDateRangeValue(int requestIndex,
            DateRangeFacetRequest request,
            int globalDocId,
            long value)
        {
            int matched = _int64RangePlans[requestIndex]!.Find(value);
            if (matched >= 0)
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[matched].Label);
            else if (!_int64RangePlans[requestIndex]!.IsNonOverlapping)
            {
                int checks = 0;
                foreach (int index in _int64RangePlans[requestIndex]!.FindOverlapping(value))
                {
                    if ((checks++ & 31) == 0)
                        _cancellationToken.ThrowIfCancellationRequested();
                    _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[index].Label);
                }
            }
        }

        private bool CollectDateHistogram(int requestIndex,
            DateHistogramFacetRequest request,
            NumericFieldAccessor accessor,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            if (!_numericSegmentAccessors[requestIndex].TryRead(reader, request.Field, localDocId, accessor, out var values))
                return false;

            if (!values.IsInt64)
                throw new InvalidOperationException($"Date histogram facet field '{request.Field}' has an incompatible numeric representation.");

            if (values.Int64Values.Count > 0)
            {
                foreach (long value in values.Int64Values)
                    CollectDateHistogramValue(requestIndex, request, globalDocId, value);
            }
            else
            {
                CollectDateHistogramValue(requestIndex, request, globalDocId, values.Int64Value);
            }

            return true;
        }

        private void CollectDateHistogramValue(int requestIndex, DateHistogramFacetRequest request, int globalDocId, long value)
        {
            var (start, end) = request.Interval.GetBucket(value);
            _facetsCollector.CollectDateHistogramBucket(requestIndex, globalDocId, start, end);
        }

        private bool CollectFlat(
            int requestIndex,
            string facetField,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            var plan = _flatOrdinalPlans[facetField];
            int readerIndex = _readerIndexes[reader];
            bool hasValue = false;
            if (plan.SortedSet)
            {
                // Under the segment query pin the ordinals are read in place; otherwise the
                // copying facade read is used.
                if (reader.TryGetPinnedSortedSetDocOrdinals(facetField, localDocId, out var pinnedOrdinals, out bool pinned))
                {
                    int lastOrdinal = -1;
                    foreach (int localOrdinal in pinnedOrdinals)
                    {
                        int globalOrdinal = plan.OrdinalMap.GetGlobalOrdinal(readerIndex, localOrdinal);
                        if (globalOrdinal != lastOrdinal)
                        {
                            _facetsCollector.CollectFlatDocumentOrdinal(requestIndex, globalOrdinal);
                            lastOrdinal = globalOrdinal;
                            hasValue = true;
                        }
                    }
                }
                else if (!pinned && reader.TryGetSortedSetDocOrdinals(facetField, localDocId, out var setOrdinals))
                {
                    int lastOrdinal = -1;
                    foreach (int localOrdinal in setOrdinals)
                    {
                        int globalOrdinal = plan.OrdinalMap.GetGlobalOrdinal(readerIndex, localOrdinal);
                        if (globalOrdinal != lastOrdinal)
                        {
                            _facetsCollector.CollectFlatDocumentOrdinal(requestIndex, globalOrdinal);
                            lastOrdinal = globalOrdinal;
                            hasValue = true;
                        }
                    }
                }
            }
            else if (!plan.SortedSet && reader.TryGetSortedDocOrdinal(facetField, localDocId, out int localOrdinal))
            {
                int globalOrdinal = plan.OrdinalMap.GetGlobalOrdinal(readerIndex, localOrdinal);
                _facetsCollector.CollectFlatDocumentOrdinal(requestIndex, globalOrdinal);
                hasValue = true;
            }
            return hasValue;
        }

        private bool CollectHierarchy(
            int requestIndex,
            HierarchicalFacetRequest request,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            bool hasHierarchyValue = false;
            if (reader.TryGetSortedSetView(request.Field, localDocId, out var setValues))
            {
                foreach (var value in setValues)
                {
                    if (value is null)
                        continue;

                    hasHierarchyValue |= CollectHierarchyValue(requestIndex, request, globalDocId, value);
                }
            }
            else if (reader.TryGetSortedDocValue(request.Field, localDocId, out string value))
            {
                hasHierarchyValue = CollectHierarchyValue(requestIndex, request, globalDocId, value);
            }
            return hasHierarchyValue;
        }

        private bool CollectHierarchyValue(
            int requestIndex,
            HierarchicalFacetRequest request,
            int globalDocId,
            string encodedValue)
        {
            if (!FacetPathEncoder.IsEncodedPath(encodedValue))
                return false;

            if (FacetPathEncoder.TryGetImmediateChild(encodedValue, request.ParentPath, out string? child))
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, child!);

            return true;
        }

        public IReadOnlyList<FacetResult> GetResults() => GetResults(_cancellationToken);

        public IReadOnlyList<FacetResult> GetResults(CancellationToken cancellationToken)
            => _facetsCollector.GetResults(cancellationToken);

        private sealed class FlatFacetOrdinalPlan(
            string field,
            bool sortedSet,
            OrdinalMap ordinalMap,
            bool hasDocValues)
        {
            public string Field { get; } = field;
            public bool SortedSet { get; } = sortedSet;
            public OrdinalMap OrdinalMap { get; } = ordinalMap;
            public bool HasDocValues { get; } = hasDocValues;
        }
    }
}
