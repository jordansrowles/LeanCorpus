namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private TopDocs ExecuteWeight(Query owner, Weight weight, int topN, ISideCollector? sideCollector = null, SearchStop? stop = null)
    {
        if (ReferenceEquals(weight.Approximation, owner))
            throw new InvalidOperationException(
                "A custom query weight cannot use its owning query as its approximation.");
        var scorer = weight.CreateScorer(this)
            ?? throw new InvalidOperationException("Weight.CreateScorer() returned null.");

        // Stream approximation matches directly through a zero-capacity side
        // collector. This avoids materialising one ScoreDoc for every candidate
        // when a custom weight is used with exact facets or aggregations.
        var collector = new WeightedCandidateCollector(scorer, topN, sideCollector);
        SearchCore(weight.Approximation, 0, collector, stop);
        var results = collector.ToTopDocs();
        return stop is null ? results : stop.Mark(results);
    }

    /// <summary>Scores approximation matches while preserving exhaustive side collection.</summary>
    private sealed class WeightedCandidateCollector : ISideCollector
    {
        private readonly Scorer _scorer;
        private readonly ISideCollector? _sideCollector;
        private TopNCollector _collector;

        public WeightedCandidateCollector(Scorer scorer, int topN, ISideCollector? sideCollector)
        {
            _scorer = scorer;
            _sideCollector = sideCollector;
            _collector = new TopNCollector(topN);
        }

        public void Collect(int globalDocId, float score, SegmentReader reader, int localDocId)
        {
            float weightedScore = ScoreWithOwnScratch(_scorer, globalDocId, score);
            _sideCollector?.Collect(globalDocId, weightedScore, reader, localDocId);
            _collector.Collect(globalDocId, weightedScore);
        }

        public TopDocs ToTopDocs() => _collector.ToTopDocs();
    }

    /// <summary>
    /// Whether <see cref="CollectTerm"/> gives the same scores as one document at a time. With both boosts the
    /// order of multiplying would differ.
    /// </summary>
    private static bool CanScoreRuns(float boost, float[]? fieldBoosts)
        => fieldBoosts is null || boost.Equals(1f); // NOSONAR: S1244, exactly 1 means no boost.

    /// <summary>Counts every live document of a term, and collects those that can be among the first results.</summary>
    private static void CollectTerm(PostingsEnum postings, TermScoring scoring, SegmentReader reader, ref TopNCollector collector)
    {
        if (!postings.MoveNextUnchecked(out _, out _))
            return;
        bool hasDeletions = reader.HasDeletions;
        int docBase = reader.DocBase;
        Span<float> scores = stackalloc float[TermScoring.MaxDocuments];
        do
        {
            postings.GetRunUnchecked(out var docIds, out var frequencies, out int frequencyOffset);
            for (int first = 0; first < docIds.Length; first += TermScoring.MaxDocuments)
            {
                int size = Math.Min(docIds.Length - first, TermScoring.MaxDocuments);
                var some = docIds.Slice(first, size);
                int live = hasDeletions ? CountLive(reader, some) : size;
                collector.AddHits(live);
                if (collector.OnlyCounts || live == 0)
                    continue;
                scoring.Score(some, frequencies.IsEmpty ? default : frequencies.Slice(first, size), frequencyOffset, scores);
                for (int i = 0; i < some.Length; i++)
                {
                    // Until enough documents are found, the least score is minus infinity.
                    if (!(scores[i] < collector.MinScore) && (!hasDeletions || reader.IsLive(some[i])))
                        collector.CollectCandidate(docBase + some[i], scores[i]);
                }
            }
        }
        while (postings.MoveToNextRunUnchecked());
    }

    /// <summary>Adds every live document of a term with its score, by its number in the segment.</summary>
    private static void AddTermResults(List<ScoreDoc> results, PostingsEnum postings, TermScoring scoring, SegmentReader reader)
    {
        using var queryLease = reader.AcquireQueryLease();
        if (!postings.MoveNextUnchecked(out _, out _))
            return;
        bool hasDeletions = reader.HasDeletions;
        Span<float> scores = stackalloc float[TermScoring.MaxDocuments];
        do
        {
            postings.GetRunUnchecked(out var docIds, out var frequencies, out int frequencyOffset);
            for (int first = 0; first < docIds.Length; first += TermScoring.MaxDocuments)
            {
                int size = Math.Min(docIds.Length - first, TermScoring.MaxDocuments);
                var some = docIds.Slice(first, size);
                scoring.Score(some, frequencies.IsEmpty ? default : frequencies.Slice(first, size), frequencyOffset, scores);
                for (int i = 0; i < some.Length; i++)
                {
                    if (!hasDeletions || reader.IsLive(some[i]))
                        results.Add(new ScoreDoc(some[i], scores[i]));
                }
            }
        }
        while (postings.MoveToNextRunUnchecked());
    }

    private static int CountLive(SegmentReader reader, ReadOnlySpan<int> docIds)
    {
        int live = 0;
        foreach (int doc in docIds)
        {
            if (reader.IsLive(doc))
                live++;
        }

        return live;
    }

    private TopDocs SearchTermQuery(TermQuery query, int topN, ISideCollector? sideCollector = null, SearchStop? stop = null)
    {
        var qt = query.CachedQualifiedTerm ??= string.Concat(query.Field, "\x00", query.Term);
        int readerCount = _readers.Count;

        // One set of postings per segment, disposed below whichever step fails.
        var postingsArr = EnsureScratch(ref Scratch.Postings, readerCount);
        try
        {
            int globalDF = 0;
            for (int i = 0; i < readerCount; i++)
            {
                if (stop?.Check() == true)
                    return TopDocs.Empty.AsPartial();
                postingsArr[i] = _readers[i].GetPostingsEnum(qt);
                globalDF += postingsArr[i].DocFreq;
            }
            long globalCollectionFreq = RequiresCollectionStatistics(query.Field)
                ? GetGlobalCollectionFreq(qt)
                : 0;

            if (globalDF == 0)
                return TopDocs.Empty;

            // Phase 2: score using already-decoded postings
            float avgDocLength = Stats.GetAvgFieldLength(query.Field);
            var (f1, f2, f3) = ComputeTermFactors(globalDF, avgDocLength, globalCollectionFreq, query.Field);
            float boost = query.Boost;

            // Reuse the backing ScoreDoc[] across queries to avoid per-query allocation
            var collector = new TopNCollector(EnsureScratch(ref Scratch.CollectorHeap, topN), topN);

            for (int i = 0; i < readerCount; i++)
            {
                if (stop?.Check() == true)
                    break;
                ref var postings = ref postingsArr[i];
                if (postings.IsExhausted) continue;

                var reader = _readers[i];
                using var queryLease = reader.AcquireQueryLease();
                int docBase = reader.DocBase;
                bool hasDeletions = reader.HasDeletions;
                var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
                reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);

                if (sideCollector is null && CanScoreRuns(boost, fieldBoosts))
                {
                    CollectTerm(postings, new TermScoring(GetSimilarity(query.Field), (f1, f2, f3), boost, fieldLengths, fieldBoosts),
                        reader, ref collector);
                    continue;
                }

                while (postings.MoveNextUnchecked(out int docId, out int tf))
                {
                    if (hasDeletions && !reader.IsLive(docId)) continue;

                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    float score = ScoreTerm(f1, f2, f3, tf, docLength, query.Field);
                    if (boost != 1.0f) score *= boost; // NOSONAR: S1244, exactly 1 means no boost.
                    score = ApplyFieldBoost(fieldBoosts, docId, score);
                    collector.Collect(docBase + docId, score);
                    sideCollector?.Collect(docBase + docId, score, reader, docId);
                }
            }

            var results = collector.ToTopDocs();
            return stop is null ? results : stop.Mark(results);
        }
        finally
        {
            for (int i = 0; i < readerCount; i++)
                postingsArr[i].Dispose();
            // A finished cursor would keep its index files reachable until the next search on this thread.
            Array.Clear(postingsArr, 0, readerCount);
        }
    }

    /// <summary>Fast path for FunctionScoreQuery wrapping a TermQuery.
    /// Same per-segment postings scan and BM25 scoring as SearchTermQuery,
    /// but combines the numeric field value inline after field boost and
    /// before the top-N collector. Skipping the generic SearchCore dispatch
    /// avoids PrecomputeGlobalDocFreqs, per-segment ExecuteQuery, and
    /// Parallel.ForEach delegate allocations.</summary>
    private TopDocs SearchFunctionScoreTermQuery(TermQuery tq, FunctionScoreQuery fsq, int topN, ISideCollector? sideCollector = null,
        SearchStop? stop = null)
    {
        var qt = tq.CachedQualifiedTerm ??= string.Concat(tq.Field, "\x00", tq.Term);
        int readerCount = _readers.Count;

        // One set of postings per segment, disposed below whichever step fails.
        var postingsArr = EnsureScratch(ref Scratch.Postings, readerCount);
        try
        {
            int globalDF = 0;
            for (int i = 0; i < readerCount; i++)
            {
                if (stop?.Check() == true)
                    return TopDocs.Empty.AsPartial();
                postingsArr[i] = _readers[i].GetPostingsEnum(qt);
                globalDF += postingsArr[i].DocFreq;
            }
            long globalCollectionFreq = RequiresCollectionStatistics(tq.Field)
                ? GetGlobalCollectionFreq(qt)
                : 0;

            if (globalDF == 0)
                return TopDocs.Empty;

            // Compute BM25 factors once from the global doc frequency.
            float avgDocLength = Stats.GetAvgFieldLength(tq.Field);
            var (f1, f2, f3) = ComputeTermFactors(globalDF, avgDocLength, globalCollectionFreq, tq.Field);
            float boost = tq.Boost;

            // Reuse the ThreadStatic collector heap.
            var collector = new TopNCollector(EnsureScratch(ref Scratch.CollectorHeap, topN), topN, sideCollector);

            for (int i = 0; i < readerCount; i++)
            {
                if (stop?.Check() == true)
                    break;
                ref var postings = ref postingsArr[i];
                if (postings.IsExhausted) continue;

                var reader = _readers[i];
                using var queryLease = reader.AcquireQueryLease();
                collector.SetSideCollectorContext(reader);
                int docBase = reader.DocBase;
                bool hasDeletions = reader.HasDeletions;
                var fieldLengths = reader.GetFieldLengthsForQuery(tq.Field);
                reader.TryGetFieldBoosts(tq.Field, out var fieldBoosts);
                bool hasNumericDocValues = reader.TryGetNumericDocValues(
                    fsq.NumericField, out var numericValues);

                // Single pass: BM25, field boost, function score, then top-N collect.
                while (postings.MoveNextUnchecked(out int docId, out int tf))
                {
                    if (hasDeletions && !reader.IsLive(docId)) continue;

                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    float score = ScoreTerm(f1, f2, f3, tf, docLength, tq.Field);
                    if (boost != 1.0f) score *= boost; // NOSONAR: S1244, exactly 1 means no boost.
                    score = ApplyFieldBoost(fieldBoosts, docId, score);

                    // Modify the field-boosted BM25 score with the numeric doc value.
                    // Read the packed column once per segment instead of probing the
                    // sparse numeric map for every matching document.
                    if (hasNumericDocValues)
                    {
                        if (numericValues!.TryGetValue(docId, out double numericValue))
                            score = FunctionScoreQuery.Combine(score, numericValue, fsq.Mode);
                    }
                    else if (reader.TryGetNumericValue(fsq.NumericField, docId, out double fieldValue))
                    {
                        score = FunctionScoreQuery.Combine(score, fieldValue, fsq.Mode);
                    }

                    collector.Collect(docBase + docId, score * fsq.Boost);
                }
            }

            var results = collector.ToTopDocs();
            return stop is null ? results : stop.Mark(results);
        }
        finally
        {
            for (int i = 0; i < readerCount; i++)
                postingsArr[i].Dispose();
            // A finished cursor would keep its index files reachable until the next search on this thread.
            Array.Clear(postingsArr, 0, readerCount);
        }
    }
}
