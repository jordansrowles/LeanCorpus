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

    private bool UsesBlockMaxWand(BooleanQuery query)
    {
        if (!_config.EnableBlockMaxWand || _config.PerFieldSimilarities is not null ||
            query.MinimumNumberShouldMatch > 1)
        {
            return false;
        }

        foreach (var clause in query.Clauses)
        {
            if (clause.Occur != Occur.Should)
                return false;
        }

        return true;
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
                if ((mustCount > 0 || requiredRanges == 0 && shouldCount <= MaxScannedShouldClauses)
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

    /// <summary>The most SHOULD clauses merged by scanning each one's current document. More than that use a heap.</summary>
    private const int MaxScannedShouldClauses = 64;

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
                // Sort Must enums by DocFreq ascending, so the rarest term leads.
                int leaderIdx = 0;
                for (int i = 1; i < mustCount; i++)
                {
                    if (mustEnums![i].DocFreq < mustEnums[leaderIdx].DocFreq)
                        leaderIdx = i;
                }
                if (leaderIdx != 0)
                {
                    (mustEnums![0], mustEnums[leaderIdx]) = (mustEnums[leaderIdx], mustEnums[0]);
                    (mustFactors![0], mustFactors[leaderIdx]) = (mustFactors[leaderIdx], mustFactors[0]);
                    (mustFields![0], mustFields[leaderIdx]) = (mustFields[leaderIdx], mustFields[0]);
                    (mustFieldLens![0], mustFieldLens[leaderIdx]) = (mustFieldLens[leaderIdx], mustFieldLens[0]);
                    (mustFieldBoosts![0], mustFieldBoosts[leaderIdx]) = (mustFieldBoosts[leaderIdx], mustFieldBoosts[0]);
                    (mustBoosts![0], mustBoosts[leaderIdx]) = (mustBoosts[leaderIdx], mustBoosts[0]);
                }

                // Stream through leader, advance followers. Every cursor here is owned by
                // this method and the caller's segment query lease pins its backing state,
                // so the unchecked cursor steps are safe (ADR011, ADR027). Each step
                // returns the current document and frequency, so no guarded getter is read.
                Span<int> mustFreqs = stackalloc int[mustCount];
                while (mustEnums![0].MoveNextUnchecked(out int docId, out mustFreqs[0]))
                {
                    if (hasDeletions && !reader.IsLive(docId)) continue;

                    // Check all followers match this doc
                    bool allMatch = true;
                    for (int i = 1; i < mustCount; i++)
                    {
                        if (!mustEnums[i].AdvanceUnchecked(docId, out int followerDoc, out mustFreqs[i]) || followerDoc != docId)
                        {
                            allMatch = false;
                            break;
                        }
                    }
                    if (!allMatch) continue;

                    // Check MustNot exclusions
                    bool excluded = false;
                    for (int i = 0; i < mustNotCount; i++)
                    {
                        if (mustNotEnums![i].AdvanceUnchecked(docId, out int excludedDoc, out _) && excludedDoc == docId)
                        {
                            excluded = true;
                            break;
                        }
                    }
                    if (excluded || ranges.Exclude(docId)) continue;

                    // Compute BM25 score summed across Must terms (using per-field lengths)
                    float score = 0f;
                    for (int i = 0; i < mustCount; i++)
                    {
                        int docLength = mustFieldLens![i] is { } mfl && (uint)docId < (uint)mfl.Length ? mfl.Span[docId] : 1;
                        score += mustBoosts![i] * ApplyFieldBoost(mustFieldBoosts![i], docId, ScoreTerm(
                            mustFactors![i].Idf, mustFactors[i].K1BOverAvgDL, mustFactors[i].CollectionProb,
                            mustFreqs[i], docLength, mustFields![i]));
                    }

                    ranges.AddScore(docId, ref score);

                    // Add Should bonus
                    int shouldMatches = 0;
                    for (int i = 0; i < shouldCount; i++)
                    {
                        if (shouldEnums![i].AdvanceUnchecked(docId, out int shouldDoc, out int shouldFreq) && shouldDoc == docId)
                        {
                            shouldMatches++;
                            int docLength = shouldFieldLens![i] is { } sfl && (uint)docId < (uint)sfl.Length ? sfl.Span[docId] : 1;
                            score += shouldBoosts![i] * ApplyFieldBoost(shouldFieldBoosts![i], docId, ScoreTerm(
                                shouldFactors![i].Idf, shouldFactors[i].K1BOverAvgDL, shouldFactors[i].CollectionProb,
                                shouldFreq, docLength, shouldFields![i]));
                        }
                    }

                    if (shouldMatches >= minimumShouldMatch)
                        collector.Collect(docBase + docId, score);
                }
            }
            else
            {
                // Should-only: streaming OR merge across all Should PostingsEnums.
                var localShouldEnums = shouldEnums!;

                // WAND path: check capability, then use block-max scoring.
                bool useWand = _config.EnableBlockMaxWand
                    && collector.ScoreMultiplier.Equals(1f)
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
                else if (shouldCount <= MaxScannedShouldClauses)
                {
                    // Unchecked steps under the caller's query lease; each cursor's current
                    // frequency is cached beside its current document.
                    Span<int> currentDocs = stackalloc int[shouldCount];
                    Span<int> currentFreqs = stackalloc int[shouldCount];
                    for (int i = 0; i < shouldCount; i++)
                        currentDocs[i] = localShouldEnums[i].MoveNextUnchecked(out int doc, out currentFreqs[i]) ? doc : int.MaxValue;

                    while (true)
                    {
                        int minDoc = int.MaxValue;
                        for (int i = 0; i < shouldCount; i++)
                        {
                            if (currentDocs[i] < minDoc)
                                minDoc = currentDocs[i];
                        }
                        if (minDoc == int.MaxValue) break;

                        if (hasDeletions && !reader.IsLive(minDoc))
                        {
                            for (int i = 0; i < shouldCount; i++)
                            {
                                if (currentDocs[i] == minDoc)
                                    currentDocs[i] = localShouldEnums[i].MoveNextUnchecked(out int doc, out currentFreqs[i]) ? doc : int.MaxValue;
                            }
                            continue;
                        }

                        float score = 0f;
                        int shouldMatches = 0;
                        for (int i = 0; i < shouldCount; i++)
                        {
                            if (currentDocs[i] == minDoc)
                            {
                                shouldMatches++;
                                int docLength = shouldFieldLens![i] is { } fl && (uint)minDoc < (uint)fl.Length ? fl.Span[minDoc] : 1;
                                score += shouldBoosts![i] * ApplyFieldBoost(shouldFieldBoosts![i], minDoc, ScoreTerm(
                                    shouldFactors![i].Idf, shouldFactors[i].K1BOverAvgDL, shouldFactors[i].CollectionProb,
                                    currentFreqs[i], docLength, shouldFields![i]));
                                currentDocs[i] = localShouldEnums[i].MoveNextUnchecked(out int doc, out currentFreqs[i]) ? doc : int.MaxValue;
                            }
                        }

                        bool excluded = false;
                        for (int i = 0; i < mustNotCount; i++)
                        {
                            if (mustNotEnums![i].AdvanceUnchecked(minDoc, out int excludedDoc, out _) && excludedDoc == minDoc)
                            {
                                excluded = true;
                                break;
                            }
                        }
                        if (!excluded && shouldMatches >= minimumShouldMatch && !ranges.Exclude(minDoc))
                        {
                            ranges.AddScore(minDoc, ref score);
                            collector.Collect(docBase + minDoc, score);
                        }
                    }
                }
                else
                {
                    ExecuteShouldOnlyHeap(localShouldEnums, shouldFieldLens!, shouldFieldBoosts!, shouldFactors!,
                        shouldFields!, shouldBoosts!, mustNotEnums, reader, ref collector,
                        docBase, hasDeletions, shouldCount, mustNotCount,
                        minimumShouldMatch);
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

    /// <summary>
    /// Whether every term has score limits for its blocks. The limits do not include field boosts. Not inlined, because
    /// the same test inside the query loop's method made the compiled loop about 3% slower for every OR query.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HaveUsableBlockLimits(PostingsEnum[] postings, float[]?[] fieldBoosts, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!postings[i].HasBlockMetadata || fieldBoosts[i] is not null)
                return false;
        }

        return true;
    }

    private void ExecuteShouldOnlyWand(
        PostingsEnum[] shouldEnums,
        ReadOnlyMemory<int>?[] shouldFieldLens,
        float[]?[] shouldFieldBoosts,
        (float Idf, float K1BOverAvgDL, float CollectionProb)[] shouldFactors,
        string[] shouldFields,
        SegmentReader reader,
        bool hasDeletions,
        ref TopNCollector collector,
        int shouldCount)
    {
        var scorers = new BlockMaxWandScorer.TermScorer[shouldCount];

        for (int i = 0; i < shouldCount; i++)
        {
            var blockEnum = shouldEnums[i].BlockEnum;
            var (f1, f2, f3) = shouldFactors[i];
            float avgDl = Stats.GetAvgFieldLength(shouldFields[i]);

            scorers[i] = new BlockMaxWandScorer.TermScorer(
                blockEnum, f1, f2, f3,
                _similarity.ScoreLmPrecomputed,
                avgDl,
                shouldFieldLens[i], shouldFieldBoosts[i]);
        }

        var wand = new BlockMaxWandScorer(scorers);
        wand.ScoreInto(ref collector, hasDeletions ? reader.IsLive : null, reader.DocBase);
        Interlocked.Increment(ref _blockMaxWandSegmentSearches);
        Interlocked.Add(ref _blockMaxWandBlocksSkipped, wand.BlocksSkipped);
    }

    private long _blockMaxWandSegmentSearches;
    private long _blockMaxWandBlocksSkipped;

    /// <summary>How many segments this searcher has searched with block-max WAND, so that tests can tell which path ran.</summary>
    internal long BlockMaxWandSegmentSearches => Interlocked.Read(ref _blockMaxWandSegmentSearches);

    /// <summary>How many postings blocks block-max WAND has skipped for this searcher.</summary>
    internal long BlockMaxWandBlocksSkipped => Interlocked.Read(ref _blockMaxWandBlocksSkipped);

    private void ExecuteShouldOnlyHeap(
        PostingsEnum[] se, ReadOnlyMemory<int>?[] sfl, float[]?[] sfb,
        (float Idf, float K1BOverAvgDL, float CollectionProb)[] shouldFactors,
        string[] shouldFields,
        float[] shouldBoosts,
        PostingsEnum[]? mustNotEnums,
        SegmentReader reader, ref TopNCollector collector,
        int docBase, bool hasDeletions, int shouldCount, int mustNotCount,
        int minimumShouldMatch)
    {
        // Unchecked steps under the caller's query lease; each cursor's current frequency is
        // cached by clause index beside the heap.
        Span<int> heapDocs = stackalloc int[shouldCount];
        Span<int> heapIdx = stackalloc int[shouldCount];
        Span<int> currentFreqs = stackalloc int[shouldCount];
        int heapSize = 0;

        // Build initial heap
        for (int i = 0; i < shouldCount; i++)
        {
            if (se[i].MoveNextUnchecked(out int doc, out currentFreqs[i]))
            {
                heapDocs[heapSize] = doc;
                heapIdx[heapSize] = i;
                heapSize++;
                SiftUp(heapDocs, heapIdx, heapSize - 1);
            }
        }

        while (heapSize > 0)
        {
            int minDoc = heapDocs[0];
            float score = 0f;
            bool anyLive = false;
            int shouldMatches = 0;

            // Extract all enums at minDoc from the heap root.
            while (heapSize > 0 && heapDocs[0] == minDoc)
            {
                int idx = PopRoot(heapDocs, heapIdx, ref heapSize);

                if (!hasDeletions || reader.IsLive(minDoc))
                {
                    anyLive = true;
                    shouldMatches++;
                    int docLength = sfl[idx] is { } fl && (uint)minDoc < (uint)fl.Length ? fl.Span[minDoc] : 1;
                    score += shouldBoosts[idx] * ApplyFieldBoost(sfb[idx], minDoc, ScoreTerm(
                        shouldFactors[idx].Idf, shouldFactors[idx].K1BOverAvgDL,
                        shouldFactors[idx].CollectionProb, currentFreqs[idx], docLength,
                        shouldFields[idx]));
                }

                // Advance and re-insert if not exhausted.
                if (se[idx].MoveNextUnchecked(out int nextDoc, out currentFreqs[idx]))
                    InsertHeap(heapDocs, heapIdx, ref heapSize, nextDoc, idx);
            }

            // Check MustNot.
            if (anyLive)
            {
                bool excluded = false;
                for (int i = 0; i < mustNotCount; i++)
                {
                    if (mustNotEnums![i].AdvanceUnchecked(minDoc, out int excludedDoc, out _) && excludedDoc == minDoc)
                    { excluded = true; break; }
                }
                if (!excluded && shouldMatches >= minimumShouldMatch)
                    collector.Collect(docBase + minDoc, score);
            }
        }
    }

    private static void SiftUp(Span<int> heapDocs, Span<int> heapIdx, int idx)
    {
        int doc = heapDocs[idx];
        int enumIdx = heapIdx[idx];
        while (idx > 0)
        {
            int parent = (idx - 1) >> 1;
            if (heapDocs[parent] <= doc) break;
            heapDocs[idx] = heapDocs[parent];
            heapIdx[idx] = heapIdx[parent];
            idx = parent;
        }
        heapDocs[idx] = doc;
        heapIdx[idx] = enumIdx;
    }

    private static void SiftDown(Span<int> heapDocs, Span<int> heapIdx, int idx, int heapSize)
    {
        int doc = heapDocs[idx];
        int enumIdx = heapIdx[idx];
        while (true)
        {
            int child = (idx << 1) + 1;
            if (child >= heapSize) break;
            if (child + 1 < heapSize && heapDocs[child + 1] < heapDocs[child])
                child++;
            if (doc <= heapDocs[child]) break;
            heapDocs[idx] = heapDocs[child];
            heapIdx[idx] = heapIdx[child];
            idx = child;
        }
        heapDocs[idx] = doc;
        heapIdx[idx] = enumIdx;
    }

    /// <summary>Removes and returns the enum index at the heap root, then restores the heap invariant.</summary>
    private static int PopRoot(Span<int> heapDocs, Span<int> heapIdx, ref int heapSize)
    {
        int result = heapIdx[0];
        heapSize--;
        if (heapSize > 0)
        {
            heapDocs[0] = heapDocs[heapSize];
            heapIdx[0] = heapIdx[heapSize];
            SiftDown(heapDocs, heapIdx, 0, heapSize);
        }
        return result;
    }

    /// <summary>Inserts a doc ID and enum index into the heap.</summary>
    private static void InsertHeap(Span<int> heapDocs, Span<int> heapIdx, ref int heapSize, int docId, int enumIdx)
    {
        heapDocs[heapSize] = docId;
        heapIdx[heapSize] = enumIdx;
        SiftUp(heapDocs, heapIdx, heapSize);
        heapSize++;
    }
}
