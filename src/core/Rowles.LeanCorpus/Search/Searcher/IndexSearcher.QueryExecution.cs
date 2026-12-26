using System.Buffers;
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
}
