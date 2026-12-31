using System.Buffers;
using System.Runtime.CompilerServices;
namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAllTermQueryBoolean(BooleanQuery bq)
    {
        foreach (var clause in bq.Clauses)
        {
            if (clause.Query is not TermQuery)
                return false;
        }
        return bq.Clauses.Count > 0;
    }

    /// <summary>
    /// Fast path for BooleanQuery where all clauses are TermQuery.
    /// Computes global DFs inline without the generic PrecomputeGlobalDocFreqs tree walk.
    /// </summary>
    private TopDocs SearchBooleanTermQueryFast(BooleanQuery bq, int topN, ISideCollector? sideCollector = null, SearchStop? stop = null)
    {
        var clauses = bq.Clauses;

        // A term that several clauses have is counted for each, which costs less than looking for repeats.
        string[] qualifiedTerms = new string[clauses.Count];
        for (int i = 0; i < qualifiedTerms.Length; i++)
        {
            var tq = (TermQuery)clauses[i].Query;
            qualifiedTerms[i] = tq.CachedQualifiedTerm ??= string.Concat(tq.Field, "\x00", tq.Term);
        }

        int[] totals = CountDocuments(qualifiedTerms);
        var globalDFs = new Dictionary<(string Field, string Term), int>(clauses.Count);
        for (int i = 0; i < totals.Length; i++)
        {
            var tq = (TermQuery)clauses[i].Query;
            globalDFs[(tq.Field, tq.Term)] = totals[i];
        }

        var collector = new TopNCollector(topN, sideCollector);

        if (sideCollector is not null)
        {
            foreach (var reader in _readers)
            {
                if (stop?.Check() == true)
                    break;
                collector.SetSideCollectorContext(reader);
                ExecuteBooleanQuery(bq, reader, globalDFs, ref collector);
            }
        }
        else if (!CanSearchSegmentsInParallel())
        {
            foreach (var reader in _readers)
            {
                if (stop?.Check() == true)
                    break;
                ExecuteBooleanQuery(bq, reader, globalDFs, ref collector);
            }
        }
        else
        {
            var lockObj = new Lock();
            int maxDop = ResolvedSearchConcurrency;
            Parallel.ForEach(_readers, ParallelSegments(maxDop, stop), reader =>
            {
                if (stop?.Check() == true)
                    return;
                var localCollector = new TopNCollector(topN);
                ExecuteBooleanQuery(bq, reader, globalDFs, ref localCollector);
                var localDocs = localCollector.ToTopDocs();
                lock (lockObj)
                {
                    collector.MergeTopDocs(localDocs);
                }
            });
        }

        var results = collector.ToTopDocs();
        if (stop is { IsStopped: true })
            return results.AsPartial();
        if (UsesBlockMaxWand(bq))
            return new TopDocs(CountCore(bq), results.ScoreDocs);

        return results;
    }

    private void ExecuteBooleanQuery(BooleanQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        float previousMultiplier = collector.ScoreMultiplier;
        collector.ScoreMultiplier = previousMultiplier * query.Boost;
        try
        {
            using var segmentLease = reader.AcquireQueryLease();
            var clauses = query.Clauses;
            if (clauses.Count == 0) return;

            // Single-pass clause counting + TermQuery check (no List<Query> allocs)
            int mustCount = 0, shouldCount = 0, mustNotCount = 0;
            int requiredRanges = 0, prohibitedRanges = 0;
            bool allTermQueries = true;
            foreach (var clause in clauses)
            {
                if (clause.Occur != Occur.Should && IsNumberRange(clause.Query))
                {
                    if (clause.Occur == Occur.Must) requiredRanges++;
                    else prohibitedRanges++;
                    continue;
                }

                switch (clause.Occur)
                {
                    case Occur.Must: mustCount++; break;
                    case Occur.Should: shouldCount++; break;
                    case Occur.MustNot: mustNotCount++; break;
                }
                if (clause.Query is not TermQuery) allTermQueries = false;
            }

            if (mustCount == 0 && shouldCount == 0 && requiredRanges == 0) return;

            // Fast path: all clauses are TermQuery → streaming PostingsEnum merge
            if (allTermQueries)
            {
                if (requiredRanges == 0 && prohibitedRanges == 0)
                {
                    ExecuteBooleanStreaming(clauses, reader, globalDFs, ref collector,
                        mustCount, shouldCount, mustNotCount, query.MinimumNumberShouldMatch, default(NoRangeClauses));
                    return;
                }

                // The terms must decide which documents to look at, so a range alone cannot be required.
                if ((mustCount > 0 || requiredRanges == 0)
                    && TryCreateRangeClauses(clauses, reader, requiredRanges, prohibitedRanges, out var ranges))
                {
                    ExecuteBooleanStreaming(clauses, reader, globalDFs, ref collector,
                        mustCount, shouldCount, mustNotCount, query.MinimumNumberShouldMatch, ranges);
                    return;
                }
            }
            else if (mustCount == 1 && shouldCount == 0 && mustNotCount == 0 && query.MinimumNumberShouldMatch == 0
                && TryExecuteTermsInRanges(clauses, reader, globalDFs, ref collector, requiredRanges, prohibitedRanges))
            {
                return;
            }

            // Fallback for complex sub-queries (nested BooleanQuery, RangeQuery, etc.)
            ExecuteBooleanFallback(query, reader, globalDFs, ref collector);
        }
        finally
        {
            collector.ScoreMultiplier = previousMultiplier;
        }
    }

    private TermScoring[] TermScorings(string[] fields, (float, float, float)[] factors, float[] boosts,
        ReadOnlyMemory<int>?[] fieldLengths, float[]?[] fieldBoosts, int count)
    {
        var scoring = new TermScoring[count];
        for (int i = 0; i < count; i++)
            scoring[i] = new TermScoring(GetSimilarity(fields[i]), factors[i], boosts[i], fieldLengths[i], fieldBoosts[i]);
        return scoring;
    }

    /// <summary>
    /// Streaming BooleanQuery execution when all clauses are terms, apart from the number ranges in
    /// <paramref name="ranges"/>, which are not in the clause counts. Uses PostingsEnum merge instead of
    /// materialising HashSets and score maps.
    /// </summary>
    private void ExecuteBooleanStreaming<TRanges>(IReadOnlyList<BooleanClause> clauses,
        SegmentReader reader, Dictionary<(string Field, string Term), int> globalDFs,
        ref TopNCollector collector, int mustCount, int shouldCount, int mustNotCount,
        int requestedMinimumShouldMatch, TRanges ranges)
        where TRanges : struct, IRangeClauses
    {
        var mustEnums = mustCount > 0 ? new PostingsEnum[mustCount] : null;
        var mustFactors = mustCount > 0 ? new (float Idf, float K1BOverAvgDL, float CollectionProb)[mustCount] : null;
        var mustFields = mustCount > 0 ? new string[mustCount] : null;
        var shouldEnums = shouldCount > 0 ? new PostingsEnum[shouldCount] : null;
        var shouldFactors = shouldCount > 0 ? new (float Idf, float K1BOverAvgDL, float CollectionProb)[shouldCount] : null;
        var shouldFields = shouldCount > 0 ? new string[shouldCount] : null;
        var mustNotEnums = mustNotCount > 0 ? new PostingsEnum[mustNotCount] : null;
        // Each term clause's own boost multiplies that clause's score contribution.
        var mustBoosts = mustCount > 0 ? new float[mustCount] : null;
        var shouldBoosts = shouldCount > 0 ? new float[shouldCount] : null;

        int mi = 0, si = 0, mni = 0;

        try
        {
            foreach (var clause in clauses)
            {
                if (clause.Query is not TermQuery tq)
                    continue;
                var qt = tq.CachedQualifiedTerm ??= string.Concat(tq.Field, "\x00", tq.Term);
                var postings = reader.GetPostingsEnum(qt);

                // Absent from this segment: behaviour depends on Occur.
                if (postings.DocFreq == 0)
                {
                    postings.Dispose();

                    if (clause.Occur == Occur.Must)
                        return;

                    continue;
                }

                // Only calculate scoring factors for clauses that survived.
                int docFreq = globalDFs.GetValueOrDefault((tq.Field, tq.Term), postings.DocFreq);
                long collectionFreq = RequiresCollectionStatistics(tq.Field)
                    ? GetGlobalCollectionFreq(qt)
                    : 0;
                float avgDocLength = Stats.GetAvgFieldLength(tq.Field);
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, tq.Field);

                switch (clause.Occur)
                {
                    case Occur.Must:
                        mustEnums![mi] = postings;
                        mustFactors![mi] = (f1, f2, f3);
                        mustBoosts![mi] = tq.Boost;
                        mustFields![mi] = tq.Field;
                        mi++;
                        break;
                    case Occur.Should:
                        shouldEnums![si] = postings;
                        shouldFactors![si] = (f1, f2, f3);
                        shouldBoosts![si] = tq.Boost;
                        shouldFields![si] = tq.Field;
                        si++;
                        break;
                    case Occur.MustNot:
                        mustNotEnums![mni] = postings;
                        mni++;
                        break;
                }
            }

            mustCount = mi;
            shouldCount = si;
            mustNotCount = mni;

            if (mustCount == 0 && shouldCount == 0)
                return;

            int minimumShouldMatch = requestedMinimumShouldMatch;
            if (mustCount == 0 && minimumShouldMatch == 0)
                minimumShouldMatch = 1;
            if (minimumShouldMatch > shouldCount)
                return;

            int docBase = reader.DocBase;
            bool hasDeletions = reader.HasDeletions;

            // Resolve field-length arrays once per clause to avoid per-doc dictionary lookups
            var mustFieldLens = mustCount > 0 ? new ReadOnlyMemory<int>?[mustCount] : null;
            var mustFieldBoosts = mustCount > 0 ? new float[]?[mustCount] : null;
            for (int i = 0; i < mustCount; i++)
            {
                mustFieldLens![i] = reader.GetFieldLengthsForQuery(mustFields![i]);
                reader.TryGetFieldBoosts(mustFields[i], out mustFieldBoosts![i]);
            }
            var shouldFieldLens = shouldCount > 0 ? new ReadOnlyMemory<int>?[shouldCount] : null;
            var shouldFieldBoosts = shouldCount > 0 ? new float[]?[shouldCount] : null;
            for (int i = 0; i < shouldCount; i++)
            {
                shouldFieldLens![i] = reader.GetFieldLengthsForQuery(shouldFields![i]);
                reader.TryGetFieldBoosts(shouldFields[i], out shouldFieldBoosts![i]);
            }

            if (mustCount > 0)
            {
                ExecuteRequiredTerms(mustEnums!, TermScorings(mustFields!, mustFactors!, mustBoosts!, mustFieldLens!, mustFieldBoosts!, mustCount),
                    mustCount, shouldEnums,
                    shouldCount > 0 ? TermScorings(shouldFields!, shouldFactors!, shouldBoosts!, shouldFieldLens!, shouldFieldBoosts!, shouldCount) : null,
                    shouldCount, mustNotEnums, mustNotCount, reader, ref collector, minimumShouldMatch, ranges);
            }
            else
            {
                // Should-only: streaming OR merge across all Should PostingsEnums.
                var localShouldEnums = shouldEnums!;

                // WAND path: check capability, then use block-max scoring.
                bool useWand = _config.EnableBlockMaxWand
                    // Counting needs no scores, so there is nothing to skip.
                    && !collector.OnlyCounts
                    && collector.ScoreMultiplier.Equals(1f) // NOSONAR: S1244, exactly 1 means no boost.
                    && _config.PerFieldSimilarities is null
                    && mustNotCount == 0
                    && !ranges.Any
                    && minimumShouldMatch <= 1
                    // WAND may skip non-competitive documents. Exact facet and
                    // aggregation side collectors must see every live match.
                    && !collector.HasSideCollector
                    // Block-max upper bounds are computed without clause boosts.
                    && AllClauseBoostsAreOne(shouldBoosts!, shouldCount)
                    && HaveUsableBlockLimits(localShouldEnums, shouldFieldBoosts!, shouldCount);

                if (useWand)
                {
                    ExecuteShouldOnlyWand(localShouldEnums, shouldFieldLens!, shouldFieldBoosts!,
                        shouldFactors!, shouldFields!, reader, hasDeletions, ref collector,
                        shouldCount);
                }
                else
                {
                    var orClauses = TermScorings(shouldFields!, shouldFactors!, shouldBoosts!, shouldFieldLens!, shouldFieldBoosts!, shouldCount);
                    ExecuteShouldOnlyWindows(localShouldEnums, orClauses, shouldCount, mustNotEnums, mustNotCount,
                        reader, ref collector, minimumShouldMatch, ranges);
                }
            }
        }
        finally
        {
            if (mustEnums != null)
                for (int i = 0; i < mi; i++) mustEnums[i].Dispose();
            if (shouldEnums != null)
                for (int i = 0; i < si; i++) shouldEnums[i].Dispose();
            if (mustNotEnums != null)
                for (int i = 0; i < mni; i++) mustNotEnums[i].Dispose();
        }
    }

    /// <summary>
    /// Fallback BooleanQuery execution for mixed clause types (nested BooleanQuery, RangeQuery, etc.).
    /// Uses [ThreadStatic] scratch arrays (zero allocation steady-state). Falls back to ArrayPool
    /// when called recursively (nested BooleanQuery sub-queries).
    /// </summary>
    private void ExecuteBooleanFallback(BooleanQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        int maxDoc = reader.MaxDoc;

        // Use per-thread scratch if not already in use (handles recursive calls via ArrayPool fallback)
        bool useScratch = !Scratch.FallbackInUse;
        float[] scores;
        bool[] inCandidate;
        int[] candidateIds;
        int[] shouldMatches;

        if (useScratch)
        {
            Scratch.FallbackInUse = true;
            scores = EnsureScratch(ref Scratch.FallbackScores, maxDoc);
            inCandidate = EnsureScratch(ref Scratch.FallbackInCandidate, maxDoc);
            candidateIds = EnsureScratch(ref Scratch.FallbackCandidateIds, maxDoc);
            shouldMatches = EnsureScratch(ref Scratch.FallbackShouldMatches, maxDoc);
        }
        else
        {
            scores = ArrayPool<float>.Shared.Rent(maxDoc);
            inCandidate = ArrayPool<bool>.Shared.Rent(maxDoc);
            candidateIds = ArrayPool<int>.Shared.Rent(maxDoc);
            shouldMatches = ArrayPool<int>.Shared.Rent(maxDoc);
        }

        Array.Clear(scores, 0, maxDoc);
        Array.Clear(inCandidate, 0, maxDoc);
        Array.Clear(shouldMatches, 0, maxDoc);
        int candidateCount = 0;
        int candidateIdCount = 0;

        try
        {
            bool hasMust = false;
            foreach (var clause in query.Clauses)
            {
                if (clause.Occur == Occur.Must) { hasMust = true; break; }
            }

            // Ranges answered from their column once the other clauses have found the candidates.
            var lookups = CreateRangeLookups(query.Clauses, reader, hasMust);
            if (hasMust)
            {
                // Execute Must clauses smallest-result-first for tighter intersection
                bool first = true;
                for (int clauseIndex = 0; clauseIndex < query.Clauses.Count; clauseIndex++)
                {
                    var clause = query.Clauses[clauseIndex];
                    if (clause.Occur != Occur.Must || lookups?[clauseIndex] is not null) continue;
                    var results = ExecuteSubQuery(clause.Query, reader, globalDFs);

                    if (first)
                    {
                        foreach (var sr in results)
                        {
                            inCandidate[sr.DocId] = true;
                            scores[sr.DocId] += sr.Score;
                            candidateIds[candidateIdCount++] = sr.DocId;
                        }
                        candidateCount = candidateIdCount;
                        first = false;
                    }
                    else
                    {
                        // Early termination: no candidates left to intersect
                        if (candidateCount == 0) break;

                        // Use per-thread scratch for inClause too
                        bool[] inClause;
                        bool inClauseFromPool;
                        if (useScratch)
                        {
                            inClause = EnsureScratch(ref Scratch.FallbackInClause, maxDoc);
                            inClauseFromPool = false;
                        }
                        else
                        {
                            inClause = ArrayPool<bool>.Shared.Rent(maxDoc);
                            inClauseFromPool = true;
                        }
                        Array.Clear(inClause, 0, maxDoc);

                        foreach (var sr in results)
                        {
                            inClause[sr.DocId] = true;
                            if (inCandidate[sr.DocId])
                                scores[sr.DocId] += sr.Score;
                        }

                        // Intersect using compact candidate list instead of O(maxDoc) scan
                        int writeIdx = 0;
                        for (int c = 0; c < candidateIdCount; c++)
                        {
                            int docId = candidateIds[c];
                            if (inClause[docId])
                            {
                                candidateIds[writeIdx++] = docId;
                            }
                            else
                            {
                                inCandidate[docId] = false;
                                scores[docId] = 0;
                            }
                        }
                        candidateIdCount = writeIdx;
                        candidateCount = writeIdx;

                        if (inClauseFromPool)
                            ArrayPool<bool>.Shared.Return(inClause, clearArray: false);
                    }
                }

                if (lookups is not null)
                {
                    candidateIdCount = KeepDocumentsInRanges(query.Clauses, lookups, reader, globalDFs,
                        candidateIds.AsSpan(0, candidateIdCount), inCandidate, scores);
                    candidateCount = candidateIdCount;
                }

                // SHOULD clauses boost matching candidates
                if (candidateCount > 0)
                {
                    for (int clauseIndex = 0; clauseIndex < query.Clauses.Count; clauseIndex++)
                    {
                        var clause = query.Clauses[clauseIndex];
                        if (clause.Occur != Occur.Should) continue;
                        if (lookups?[clauseIndex] is { } preferred && preferred.IsQuickerThanSearch(candidateIdCount))
                        {
                            foreach (int docId in candidateIds.AsSpan(0, candidateIdCount))
                            {
                                if (!preferred.Contains(docId)) continue;
                                scores[docId] += preferred.Score(docId);
                                shouldMatches[docId]++;
                            }
                            continue;
                        }
                        var results = ExecuteSubQuery(clause.Query, reader, globalDFs);
                        foreach (var sr in results)
                        {
                            if (inCandidate[sr.DocId])
                            {
                                scores[sr.DocId] += sr.Score;
                                shouldMatches[sr.DocId]++;
                            }
                        }
                    }
                }
            }
            else
            {
                // SHOULD-only: all matching docs are candidates
                foreach (var clause in query.Clauses)
                {
                    if (clause.Occur != Occur.Should) continue;
                    var results = ExecuteSubQuery(clause.Query, reader, globalDFs);
                    foreach (var sr in results)
                    {
                        if (!inCandidate[sr.DocId])
                        {
                            inCandidate[sr.DocId] = true;
                            candidateIds[candidateIdCount++] = sr.DocId;
                        }
                        scores[sr.DocId] += sr.Score;
                        shouldMatches[sr.DocId]++;
                    }
                }
                candidateCount = candidateIdCount;

                if (candidateCount == 0) return;
            }

            // MUST_NOT: remove candidates using compact list
            for (int clauseIndex = 0; clauseIndex < query.Clauses.Count; clauseIndex++)
            {
                var clause = query.Clauses[clauseIndex];
                if (clause.Occur != Occur.MustNot) continue;
                if (lookups?[clauseIndex] is { } prohibited && prohibited.IsQuickerThanSearch(candidateIdCount))
                {
                    foreach (int docId in candidateIds.AsSpan(0, candidateIdCount))
                    {
                        if (inCandidate[docId] && prohibited.Contains(docId))
                            inCandidate[docId] = false;
                    }
                    continue;
                }
                var results = ExecuteSubQuery(clause.Query, reader, globalDFs);
                foreach (var sr in results)
                {
                    if (inCandidate[sr.DocId])
                    {
                        inCandidate[sr.DocId] = false;
                        candidateCount--;
                    }
                }
            }

            int docBase = reader.DocBase;
            int minimumShouldMatch = query.MinimumNumberShouldMatch;
            if (!hasMust && minimumShouldMatch == 0)
                minimumShouldMatch = 1;
            for (int c = 0; c < candidateIdCount; c++)
            {
                int d = candidateIds[c];
                if (!inCandidate[d] || !reader.IsLive(d)
                    || shouldMatches[d] < minimumShouldMatch) continue;
                collector.Collect(docBase + d, scores[d]);
            }
        }
        finally
        {
            if (useScratch)
                Scratch.FallbackInUse = false;
            else
            {
                ArrayPool<float>.Shared.Return(scores, clearArray: false);
                ArrayPool<bool>.Shared.Return(inCandidate, clearArray: false);
                ArrayPool<int>.Shared.Return(candidateIds, clearArray: false);
                ArrayPool<int>.Shared.Return(shouldMatches, clearArray: false);
            }
        }
    }

    private static readonly int OneBits = BitConverter.SingleToInt32Bits(1f);

    private static bool AllClauseBoostsAreOne(float[] boosts, int count)
    {
        for (int i = 0; i < count; i++)
        {
            // Exactly one is the only boost that leaves block-max bounds valid, so compare the
            // bit pattern rather than a tolerance.
            if (BitConverter.SingleToInt32Bits(boosts[i]) != OneBits)
                return false;
        }

        return true;
    }
}
