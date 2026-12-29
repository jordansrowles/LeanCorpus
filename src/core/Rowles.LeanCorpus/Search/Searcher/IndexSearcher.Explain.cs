using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Index;
namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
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
        if (query.Boost != 1.0f) score *= query.Boost; // NOSONAR: S1244, exactly 1 means no boost.
        float indexBoost = reader.GetFieldBoost(localDocId, query.Field);
        if (indexBoost != 1.0f) score *= indexBoost; // NOSONAR: S1244, exactly 1 means no boost.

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
        if (indexBoost != 1.0f) // NOSONAR: S1244, exactly 1 means no boost.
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
        if (query.Boost != 1.0f) // NOSONAR: S1244, exactly 1 means no boost.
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
}
