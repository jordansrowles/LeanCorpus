using System.Buffers;
using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.Spatial.Internal;
namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Partial class containing query execution dispatcher and core Boolean query logic.
/// </summary>
public sealed partial class IndexSearcher
{
    // Per-thread scratch buffers for ExecuteBooleanFallback to avoid ArrayPool rent/return per query.
    // Falls back to ArrayPool when nested (recursive BooleanQuery sub-queries).

    private static T[] EnsureScratch<T>(ref T[]? buffer, int minSize)
    {
        if (buffer is null || buffer.Length < minSize)
            buffer = new T[minSize];
        return buffer;
    }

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

    private void ExecuteQuery(Query query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        var rewritten = RewriteQuery(query);
        if (!ReferenceEquals(rewritten, query))
        {
            ExecuteQuery(rewritten, reader, globalDFs, ref collector);
            return;
        }

        // Keep the heavy state alive for this segment operation. Nested query
        // scopes push LIFO tokens so same-reader calls can reuse its state safely.
        using var segmentLease = reader.AcquireQueryLease();
        collector.SetSideCollectorContext(reader);
        if (query.CreateWeight(this) is { } weight)
        {
            ExecuteWeightOnSegment(query, weight, reader, globalDFs, ref collector);
            return;
        }

        switch (query)
        {
            case TermQuery tq:
                ExecuteTermQuery(tq, reader, globalDFs, ref collector);
                break;
            case BooleanQuery bq:
                ExecuteBooleanQuery(bq, reader, globalDFs, ref collector);
                break;
            case RangeQuery rq:
                ExecuteRangeQuery(rq, reader, ref collector);
                break;
            case Int64RangeQuery irq:
                ExecuteInt64RangeQuery(irq, reader, ref collector);
                break;
            case PhraseQuery pq:
                ExecutePhraseQuery(pq, reader, globalDFs, ref collector);
                break;
            case MultiPhraseQuery mpq:
                ExecuteMultiPhraseQuery(mpq, reader, ref collector);
                break;
            case VectorQuery vq:
                ExecuteVectorQuery(vq, reader, globalDFs, ref collector);
                break;
            case PrefixQuery pfq:
                ExecutePrefixQuery(pfq, reader, globalDFs, ref collector);
                break;
            case WildcardQuery wq:
                ExecuteWildcardQuery(wq, reader, globalDFs, ref collector);
                break;
            case FuzzyQuery fq:
                ExecuteFuzzyQuery(fq, reader, globalDFs, ref collector);
                break;
            case TermRangeQuery trq:
                ExecuteTermRangeQuery(trq, reader, globalDFs, ref collector);
                break;
            case ConstantScoreQuery csq:
                ExecuteConstantScoreQuery(csq, reader, globalDFs, ref collector);
                break;
            case DisjunctionMaxQuery dmq:
                ExecuteDisjunctionMaxQuery(dmq, reader, globalDFs, ref collector);
                break;
            case RegexpQuery rxq:
                ExecuteRegexpQuery(rxq, reader, globalDFs, ref collector);
                break;
            case FunctionScoreQuery fsq:
                ExecuteFunctionScoreQuery(fsq, reader, globalDFs, ref collector);
                break;
            case MatchAllDocsQuery madq:
                ExecuteMatchAllDocsQuery(madq, reader, ref collector);
                break;
            case MatchNoDocsQuery mndq:
                ExecuteMatchNoDocsQuery(mndq, reader, ref collector);
                break;
            case FieldExistsQuery feq:
                ExecuteFieldExistsQuery(feq, reader, ref collector);
                break;
            case SynonymQuery sq:
                ExecuteSynonymQuery(sq, reader, globalDFs, ref collector);
                break;
            case TermInSetQuery tisq:
                ExecuteTermInSetQuery(tisq, reader, ref collector);
                break;
            case TermsQuery termsQuery:
                ExecuteTermsQuery(termsQuery, reader, ref collector);
                break;
            case PointInSetQuery pisq:
                ExecutePointInSetQuery(pisq, reader, ref collector);
                break;
            case Int64PointInSetQuery ipisq:
                ExecuteInt64PointInSetQuery(ipisq, reader, ref collector);
                break;
            case BinaryRangeQuery brq:
                ExecuteBinaryRangeQuery(brq, reader, ref collector);
                break;
            case BinaryPointInSetQuery bpisq:
                ExecuteBinaryPointInSetQuery(bpisq, reader, ref collector);
                break;
            case CombinedFieldsQuery cfq:
                ExecuteCombinedFieldsQuery(cfq, reader, globalDFs, ref collector);
                break;
            case IntervalsQuery iq:
                ExecuteIntervalsQuery(iq, reader, ref collector);
                break;
            case SpanNearQuery snq:
                ExecuteSpanNearQuery(snq, reader, globalDFs, ref collector);
                break;
            case SpanOrQuery soq:
                ExecuteSpanOrQuery(soq, reader, globalDFs, ref collector);
                break;
            case SpanNotQuery snotq:
                ExecuteSpanNotQuery(snotq, reader, globalDFs, ref collector);
                break;
            case SpanQuery spanQuery:
                ExecuteGeneralSpanQuery(spanQuery, reader, ref collector);
                break;
            case GeoBoundingBoxQuery gbbq:
                ExecuteGeoBoundingBoxQuery(gbbq, reader, ref collector);
                break;
            case GeoDistanceQuery gdq:
                ExecuteGeoDistanceQuery(gdq, reader, ref collector);
                break;
            case XYBoundingBoxQuery xybbq:
                ExecuteXYBoundingBoxQuery(xybbq, reader, ref collector);
                break;
            case XYDistanceQuery xydq:
                ExecuteXYDistanceQuery(xydq, reader, ref collector);
                break;
            case GeoShapeQuery geoShapeQuery:
                ExecuteGeoShapeQuery(geoShapeQuery, reader, ref collector);
                break;
            case XYShapeQuery xyShapeQuery:
                ExecuteXYShapeQuery(xyShapeQuery, reader, ref collector);
                break;
            case BlockJoinQuery blockJoinQuery:
                ExecuteBlockJoinOnSegment(blockJoinQuery, reader, ref collector);
                break;
            default:
                // Whole-index queries (MoreLikeThis, RRF) and custom queries with neither a rewrite
                // nor a weight cannot run per segment. Fail loudly rather than matching nothing.
                throw UnsupportedComposition(query);
        }
    }

    private void ExecuteTermQuery(TermQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        var qt = query.CachedQualifiedTerm ??= string.Concat(query.Field, "\x00", query.Term);
        using var postings = reader.GetPostingsEnum(qt);
        if (postings.IsExhausted) return;

        int docFreq = globalDFs.GetValueOrDefault((query.Field, query.Term), postings.DocFreq);
        long collectionFreq = RequiresCollectionStatistics(query.Field)
            ? GetGlobalCollectionFreq(qt)
            : 0;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);
        int docBase = reader.DocBase;
        float boost = query.Boost;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        bool hasDeletions = reader.HasDeletions;
        bool hasQueryBoost = boost != 1.0f;

        while (postings.MoveNextUnchecked(out int docId, out int termFrequency))
        {
            if (hasDeletions && !reader.IsLive(docId)) continue;

            int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                ? fieldLengths.Value.Span[docId] : 1;
            float score = ScoreTerm(f1, f2, f3, termFrequency, docLength, query.Field);
            if (hasQueryBoost) score *= boost;
            score = ApplyFieldBoost(fieldBoosts, docId, score);
            collector.Collect(docBase + docId, score);
        }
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

    /// <summary>Collects sub-query results into a list (used by BooleanQuery for set operations).</summary>
    private List<ScoreDoc> ExecuteSubQuery(Query query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs)
    {
        var rewritten = RewriteQuery(query);
        if (!ReferenceEquals(rewritten, query))
            return ExecuteSubQuery(rewritten, reader, globalDFs);
        if (query.CreateWeight(this) is { } weight)
        {
            if (ReferenceEquals(weight.Approximation, query))
                throw new InvalidOperationException(
                    "A custom query weight cannot use its owning query as its approximation.");
            var candidates = ExecuteSubQuery(weight.Approximation, reader, globalDFs);
            var scorer = weight.CreateScorer(this)
                ?? throw new InvalidOperationException("Weight.CreateScorer() returned null.");
            for (int i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                candidates[i] = new ScoreDoc(
                    candidate.DocId,
                    scorer.Score(reader.DocBase + candidate.DocId, candidate.Score));
            }
            return candidates;
        }

        var results = new List<ScoreDoc>();
        switch (query)
        {
            case MatchAllDocsQuery matchAll:
                {
                    float score = matchAll.Boost;
                    for (int docId = 0; docId < reader.MaxDoc; docId++)
                    {
                        if (reader.IsLive(docId))
                            results.Add(new ScoreDoc(docId, score));
                    }
                    break;
                }
            case FuzzyQuery fuzzyQuery:
                {
                    var fuzzyCollector = new TopNCollector(Math.Max(reader.MaxDoc, 1));
                    ExecuteFuzzyQuery(fuzzyQuery, reader, globalDFs, ref fuzzyCollector);
                    foreach (var scoreDoc in fuzzyCollector.ToTopDocs().ScoreDocs)
                        results.Add(new ScoreDoc(scoreDoc.DocId - reader.DocBase, scoreDoc.Score));
                    break;
                }
            case TermQuery tq:
                {
                    var qt = tq.CachedQualifiedTerm ??= string.Concat(tq.Field, "\x00", tq.Term);
                    using var postings = reader.GetPostingsEnum(qt);
                    if (postings.IsExhausted) break;
                    int docFreq = globalDFs.GetValueOrDefault((tq.Field, tq.Term), postings.DocFreq);
                    long collectionFreq = RequiresCollectionStatistics(tq.Field)
                        ? GetGlobalCollectionFreq(qt)
                        : 0;
                    float avgDocLength = Stats.GetAvgFieldLength(tq.Field);
                    var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, tq.Field);
                    var fieldLengths = reader.GetFieldLengthsForQuery(tq.Field);
                    reader.TryGetFieldBoosts(tq.Field, out var fieldBoosts);
                    // The clause's own boost multiplies its score, as in the streaming path.
                    float clauseBoost = tq.Boost;
                    // For selective queries (fewer than 2 batches), use an inline loop to avoid
                    // stackalloc + two-pass batch overhead. The batch+SIMD path only pays off
                    // when there are many matches per term (high docFreq).
                    const int batchSize = 128;
                    if (docFreq < batchSize * 2)
                    {
                        while (postings.MoveNext())
                        {
                            int docId = postings.DocId;
                            if (!reader.IsLive(docId)) continue;
                            int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                                ? fieldLengths.Value.Span[docId] : 1;
                            float score = ScoreTerm(
                                f1, f2, f3, postings.Freq, docLength, tq.Field);
                            score = clauseBoost * ApplyFieldBoost(fieldBoosts, docId, score);
                            results.Add(new ScoreDoc(docId, score));
                        }
                    }
                    else
                    {
                        bool useBm25Batch = GetSimilarity(tq.Field) is Bm25Similarity;
                        Span<int> docIds = stackalloc int[batchSize];
                        Span<int> termFreqs = stackalloc int[batchSize];
                        Span<int> docLengths = stackalloc int[batchSize];
                        Span<float> batchScores = stackalloc float[batchSize];
                        int batchCount = 0;
                        while (postings.MoveNext())
                        {
                            int docId = postings.DocId;
                            if (!reader.IsLive(docId)) continue;
                            docIds[batchCount] = docId;
                            termFreqs[batchCount] = postings.Freq;
                            docLengths[batchCount] = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                                ? fieldLengths.Value.Span[docId] : 1;
                            batchCount++;
                            if (batchCount == batchSize)
                            {
                                if (useBm25Batch)
                                {
                                    Bm25Scorer.ScorePrecomputedBatch(f1, f2,
                                        termFreqs, docLengths, batchScores);
                                }
                                else
                                {
                                    for (int j = 0; j < batchSize; j++)
                                        batchScores[j] = ScoreTerm(
                                            f1, f2, f3, termFreqs[j], docLengths[j], tq.Field);
                                }
                                for (int j = 0; j < batchSize; j++)
                                {
                                    float score = clauseBoost * ApplyFieldBoost(fieldBoosts, docIds[j], batchScores[j]);
                                    results.Add(new ScoreDoc(docIds[j], score));
                                }
                                batchCount = 0;
                            }
                        }
                        if (batchCount > 0)
                        {
                            if (useBm25Batch)
                            {
                                Bm25Scorer.ScorePrecomputedBatch(f1, f2,
                                    termFreqs.Slice(0, batchCount), docLengths.Slice(0, batchCount),
                                    batchScores.Slice(0, batchCount));
                            }
                            else
                            {
                                for (int j = 0; j < batchCount; j++)
                                    batchScores[j] = ScoreTerm(
                                        f1, f2, f3, termFreqs[j], docLengths[j], tq.Field);
                            }
                            for (int j = 0; j < batchCount; j++)
                            {
                                float score = clauseBoost * ApplyFieldBoost(fieldBoosts, docIds[j], batchScores[j]);
                                results.Add(new ScoreDoc(docIds[j], score));
                            }
                        }
                    }
                    break;
                }
            case GeoShapeQuery geoShapeQuery:
                AddShapeSubQueryResults(
                    results,
                    reader,
                    geoShapeQuery.Field,
                    SpatialFieldKind.GeoShape,
                    geoShapeQuery.Relation,
                    PreparedShapeQuery.Prepare(geoShapeQuery),
                    geoShapeQuery.Boost);
                break;
            case XYShapeQuery xyShapeQuery:
                AddShapeSubQueryResults(
                    results,
                    reader,
                    xyShapeQuery.Field,
                    SpatialFieldKind.XYShape,
                    xyShapeQuery.Relation,
                    PreparedShapeQuery.Prepare(xyShapeQuery),
                    xyShapeQuery.Boost);
                break;
            case BooleanQuery bq:
                {
                    // Nested boolean: use a sub-collector and extract results
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteBooleanQuery(bq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case RangeQuery rq:
                {
                    reader.TryGetFieldBoosts(rq.Field, out var fieldBoosts);
                    HashSet<int>? collected = reader.HasNumericCompanionPoints(rq.Field) ? [] : null;
                    if (reader.VisitNumericRange(rq.Field, rq.Min, rq.Max, (docId, value) =>
                    {
                        if (IsWithinRange(value, rq.Min, rq.Max, rq.IncludeMin, rq.IncludeMax)
                            && (collected is null || collected.Add(docId)))
                            results.Add(new ScoreDoc(docId, ApplyFieldBoost(fieldBoosts, docId, rq.Boost)));
                    }))
                    {
                        break;
                    }

                    // A field that is only stored has its values read from the documents, as it does outside a Boolean query.
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteRangeQuery(rq, reader, ref subCollector);
                    foreach (var sd in subCollector.ToTopDocs().ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case Int64RangeQuery irq:
                {
                    reader.TryGetFieldBoosts(irq.Field, out var fieldBoosts);
                    HashSet<int>? collected = reader.HasInt64CompanionPoints(irq.Field) ? [] : null;
                    if (reader.VisitInt64Range(irq.Field, irq.Min, irq.Max, (docId, value) =>
                    {
                        if (IsWithinRange(value, irq.Min, irq.Max, irq.IncludeMin, irq.IncludeMax)
                            && (collected is null || collected.Add(docId)))
                            results.Add(new ScoreDoc(docId, ApplyFieldBoost(fieldBoosts, docId, irq.Boost)));
                    }))
                    {
                        break;
                    }

                    // A field that is only stored has its values read from the documents, as it does outside a Boolean query.
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteInt64RangeQuery(irq, reader, ref subCollector);
                    foreach (var sd in subCollector.ToTopDocs().ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case BinaryRangeQuery brq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteBinaryRangeQuery(brq, reader, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case BinaryPointInSetQuery bpisq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteBinaryPointInSetQuery(bpisq, reader, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case PrefixQuery pfq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecutePrefixQuery(pfq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case WildcardQuery wq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteWildcardQuery(wq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case TermRangeQuery trq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteTermRangeQuery(trq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case ConstantScoreQuery csq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteConstantScoreQuery(csq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case DisjunctionMaxQuery dmq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteDisjunctionMaxQuery(dmq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case RegexpQuery rxq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteRegexpQuery(rxq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case SynonymQuery sq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteSynonymQuery(sq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case FunctionScoreQuery fsq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteFunctionScoreQuery(fsq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case SpanNearQuery snq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteSpanNearQuery(snq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case SpanOrQuery soq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteSpanOrQuery(soq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case SpanNotQuery snotq:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteSpanNotQuery(snotq, reader, globalDFs, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var sd in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(sd.DocId - reader.DocBase, sd.Score));
                    break;
                }
            case SpanQuery spanQuery:
                {
                    var subCollector = new TopNCollector(reader.MaxDoc);
                    ExecuteGeneralSpanQuery(spanQuery, reader, ref subCollector);
                    var subDocs = subCollector.ToTopDocs();
                    foreach (var scoreDoc in subDocs.ScoreDocs)
                        results.Add(new ScoreDoc(scoreDoc.DocId - reader.DocBase, scoreDoc.Score));
                    break;
                }
            case VectorQuery vq:
                {
                    // The selected set is already live, scored and bounded; copy this segment's share.
                    int docBase = reader.DocBase;
                    var members = GetPreparedVectorQuery(vq).InRange(docBase, docBase + reader.MaxDoc);
                    results.EnsureCapacity(results.Count + members.Length);
                    foreach (var member in members)
                        results.Add(new ScoreDoc(member.DocId - docBase, member.Score));
                    break;
                }
            default:
                {
                    // Every other executable query uses the ordinary segment dispatcher, which throws
                    // for queries that cannot run per segment. Global IDs are converted to local once.
                    // The heap must hold every match, so it is rented rather than allocated per clause.
                    int capacity = Math.Max(reader.MaxDoc, 1);
                    var heap = ArrayPool<ScoreDoc>.Shared.Rent(capacity);
                    try
                    {
                        var subCollector = new TopNCollector(heap, capacity);
                        ExecuteQuery(query, reader, globalDFs, ref subCollector);
                        int docBase = reader.DocBase;
                        foreach (var scoreDoc in subCollector.ToTopDocs().ScoreDocs)
                            results.Add(new ScoreDoc(scoreDoc.DocId - docBase, scoreDoc.Score));
                    }
                    finally
                    {
                        ArrayPool<ScoreDoc>.Shared.Return(heap);
                    }
                    break;
                }
        }
        return results;
    }

    private void ExecuteWeightOnSegment(
        Query owner,
        Weight weight,
        SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs,
        ref TopNCollector collector)
    {
        if (ReferenceEquals(weight.Approximation, owner))
            throw new InvalidOperationException(
                "A custom query weight cannot use its owning query as its approximation.");

        var candidates = ExecuteSubQuery(weight.Approximation, reader, globalDFs);
        var scorer = weight.CreateScorer(this)
            ?? throw new InvalidOperationException("Weight.CreateScorer() returned null.");
        foreach (var candidate in candidates)
        {
            int globalDocId = reader.DocBase + candidate.DocId;
            collector.Collect(globalDocId, scorer.Score(globalDocId, candidate.Score));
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

    #region Should-only WAND for block-max skipping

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

    #endregion

    #region Should-only heap merge for large clause counts (MoreLikeThis, etc.)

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

    #endregion

    #region Binary min-heap helpers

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

    #endregion
}
