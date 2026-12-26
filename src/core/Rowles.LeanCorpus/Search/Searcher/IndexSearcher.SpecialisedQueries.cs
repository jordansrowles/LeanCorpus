using System.Numerics;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Partial class containing specialised query execution methods (Prefix, Wildcard, Fuzzy, Range, Regex, etc.).
/// </summary>
public sealed partial class IndexSearcher
{
    private void ExecuteMatchAllDocsQuery(MatchAllDocsQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        float score = query.Boost;
        int docBase = reader.DocBase;
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (reader.IsLive(docId))
                collector.Collect(docBase + docId, score);
        }
    }

    private static void ExecuteMatchNoDocsQuery(MatchNoDocsQuery query, SegmentReader reader, ref TopNCollector collector)
    {
    }

    private void ExecuteFieldExistsQuery(FieldExistsQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        float score = query.Boost;
        int docBase = reader.DocBase;
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (reader.IsLive(docId) && reader.HasFieldValue(query.Field, docId))
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
        }
    }

    private void ExecuteTermInSetQuery(TermInSetQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (query.Terms.Count == 0)
            return;

        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        int docCount = 0;

        try
        {
            foreach (var qualifiedTerm in query.QualifiedTerms)
            {
                using var postings = reader.GetPostingsEnum(qualifiedTerm);
                while (postings.MoveNextUnchecked(out int docId, out _))
                {
                    if (!reader.IsLive(docId) || seen[docId])
                        continue;

                    seen[docId] = true;
                    docIds[docCount++] = docId;
                }
            }

            int docBase = reader.DocBase;
            float score = query.Boost;
            for (int i = 0; i < docCount; i++)
            {
                int docId = docIds[i];
                collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
            }
        }
        finally
        {
            for (int i = 0; i < docCount; i++)
            {
                seen[docIds[i]] = false;
                docIds[i] = 0;
            }
        }
    }

    private void ExecuteTermsQuery(TermsQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        int docCount = 0;

        try
        {
            foreach (var qualifiedTerm in query.QualifiedTerms)
            {
                using var postings = reader.GetPostingsEnum(qualifiedTerm);
                while (postings.MoveNextUnchecked(out int docId, out _))
                {
                    if (!reader.IsLive(docId) || seen[docId])
                        continue;

                    seen[docId] = true;
                    docIds[docCount++] = docId;
                }
            }

            int docBase = reader.DocBase;
            float score = query.Boost;
            for (int i = 0; i < docCount; i++)
            {
                int docId = docIds[i];
                collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
            }
        }
        finally
        {
            for (int i = 0; i < docCount; i++)
            {
                seen[docIds[i]] = false;
                docIds[i] = 0;
            }
        }
    }

    private void ExecuteSynonymQuery(
        SynonymQuery query,
        SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs,
        ref TopNCollector collector)
    {
        var frequencies = EnsureScratch(ref Scratch.PatternCounts, reader.MaxDoc);
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        int docCount = 0;
        int blendedDocFreq = 0;
        long collectionFreq = 0;

        for (int i = 0; i < query.Terms.Count; i++)
        {
            string term = query.Terms[i];
            int docFreq = globalDFs.GetValueOrDefault((query.Field, term));
            if (docFreq > blendedDocFreq)
                blendedDocFreq = docFreq;
            if (RequiresCollectionStatistics(query.Field))
                collectionFreq += GetGlobalCollectionFreq(query.QualifiedTerms[i]);
        }

        if (blendedDocFreq == 0)
            return;

        try
        {
            foreach (var qualifiedTerm in query.QualifiedTerms)
            {
                using var postings = reader.GetPostingsEnum(qualifiedTerm);
                while (postings.MoveNextUnchecked(out int docId, out int frequency))
                {
                    if (!reader.IsLive(docId))
                        continue;
                    if (!seen[docId])
                    {
                        seen[docId] = true;
                        docIds[docCount++] = docId;
                    }
                    frequencies[docId] += frequency;
                }
            }

            float avgDocLength = Stats.GetAvgFieldLength(query.Field);
            var (f1, f2, f3) = ComputeTermFactors(
                blendedDocFreq, avgDocLength, collectionFreq, query.Field);
            var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
            reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
            int docBase = reader.DocBase;

            for (int i = 0; i < docCount; i++)
            {
                int docId = docIds[i];
                int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                    ? fieldLengths.Value.Span[docId]
                    : 1;
                float score = ScoreTerm(
                    f1, f2, f3, frequencies[docId], docLength, query.Field) * query.Boost;
                collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
            }
        }
        finally
        {
            for (int i = 0; i < docCount; i++)
            {
                int docId = docIds[i];
                frequencies[docId] = 0;
                seen[docId] = false;
                docIds[i] = 0;
            }
        }
    }

    private void ExecutePointInSetQuery(PointInSetQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (query.Points.Count == 0)
            return;

        var pointSet = query.Points.ToHashSet();
        var matches = reader.GetNumericPointsInSet(query.Field, pointSet);
        if (matches.Count == 0)
            return;

        int docBase = reader.DocBase;
        float score = query.Boost;
        foreach (var match in matches)
            collector.Collect(docBase + match.DocId, ApplyFieldBoost(reader, match.DocId, query.Field, score));
    }

    private void ExecuteInt64PointInSetQuery(Int64PointInSetQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (query.Points.Count == 0)
            return;

        var pointSet = query.Points.ToHashSet();
        var matches = reader.GetInt64PointsInSet(query.Field, pointSet);
        if (matches.Count == 0)
            return;

        int docBase = reader.DocBase;
        float score = query.Boost;
        foreach (var match in matches)
            collector.Collect(docBase + match.DocId, ApplyFieldBoost(reader, match.DocId, query.Field, score));
    }

    private static bool IsWithinBinaryRange(ReadOnlySpan<byte> value, BinaryRangeQuery query)
    {
        if (query.Lower is { } lower)
        {
            int comparison = value.SequenceCompareTo(lower.Span);
            if (comparison < 0 || (comparison == 0 && !query.IncludeLower))
                return false;
        }
        if (query.Upper is { } upper)
        {
            int comparison = value.SequenceCompareTo(upper.Span);
            if (comparison > 0 || (comparison == 0 && !query.IncludeUpper))
                return false;
        }
        return true;
    }

    private void ExecuteBinaryRangeQuery(
        BinaryRangeQuery query,
        SegmentReader reader,
        ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        float score = query.Boost;
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (!reader.IsLive(docId) ||
                !reader.TryGetBinaryDocValues(query.Field, docId, out var values))
            {
                continue;
            }

            foreach (var value in values)
            {
                if (!IsWithinBinaryRange(value, query))
                    continue;
                collector.Collect(
                    docBase + docId,
                    ApplyFieldBoost(reader, docId, query.Field, score));
                break;
            }
        }
    }

    private void ExecuteBinaryPointInSetQuery(
        BinaryPointInSetQuery query,
        SegmentReader reader,
        ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        float score = query.Boost;
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (!reader.IsLive(docId) ||
                !reader.TryGetBinaryDocValues(query.Field, docId, out var values))
            {
                continue;
            }

            foreach (var value in values)
            {
                if (!query.Contains(value))
                    continue;
                collector.Collect(
                    docBase + docId,
                    ApplyFieldBoost(reader, docId, query.Field, score));
                break;
            }
        }
    }

    private void ExecuteCombinedFieldsQuery(
        CombinedFieldsQuery query,
        SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs,
        ref TopNCollector collector)
    {
        if (query.Fields.Count == 0 || query.Terms.Count == 0)
            return;

        var totalScores = EnsureScratch(ref Scratch.PatternScores, reader.MaxDoc);
        var seenDocs = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var matchedTermCounts = EnsureScratch(ref Scratch.PatternCounts, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        var termPseudoFrequencies = EnsureScratch(ref Scratch.PatternScratchScores, reader.MaxDoc);
        var termDocIds = EnsureScratch(ref Scratch.PatternScratchDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var term in query.Terms)
            {
                int termDocCount = 0;
                foreach (var field in query.Fields)
                {
                    float avgFieldLength = Stats.GetAvgFieldLength(field);
                    using var postings = reader.GetPostingsEnum(string.Concat(field, "\x00", term));
                    while (postings.MoveNext())
                    {
                        int docId = postings.DocId;
                        if (!reader.IsLive(docId))
                            continue;

                        if (termPseudoFrequencies[docId] == 0f)
                            termDocIds[termDocCount++] = docId;

                        float fieldWeight = query.GetFieldWeight(field) * reader.GetFieldBoost(docId, field);
                        int docLength = reader.GetFieldLength(docId, field);
                        termPseudoFrequencies[docId] += Bm25Scorer.NormaliseFieldTermFrequency(
                            postings.Freq,
                            docLength,
                            avgFieldLength,
                            fieldWeight);
                    }
                }

                if (termDocCount == 0)
                    continue;

                int unionDocFreq = globalDFs.TryGetValue((CombinedFieldsDocFreqKey, term), out int precomputedDocFreq)
                    ? precomputedDocFreq
                    : ComputeCombinedFieldUnionDocFreq(query, term);
                float idf = Bm25Scorer.Idf(_totalDocCount, unionDocFreq);
                for (int i = 0; i < termDocCount; i++)
                {
                    int docId = termDocIds[i];
                    float score = Bm25Scorer.ScoreCombinedWithIdf(idf, termPseudoFrequencies[docId]);
                    if (score <= 0f)
                    {
                        termPseudoFrequencies[docId] = 0f;
                        termDocIds[i] = 0;
                        continue;
                    }

                    totalScores[docId] += score;
                    matchedTermCounts[docId]++;
                    if (!seenDocs[docId])
                    {
                        seenDocs[docId] = true;
                        docIds[docCount++] = docId;
                    }

                    termPseudoFrequencies[docId] = 0f;
                    termDocIds[i] = 0;
                }
            }

            int docBase = reader.DocBase;
            float queryBoost = query.Boost;
            for (int i = 0; i < docCount; i++)
            {
                int docId = docIds[i];
                if (matchedTermCounts[docId] >= query.MinimumShouldMatch)
                    collector.Collect(docBase + docId, totalScores[docId] * queryBoost);
            }
        }
        finally
        {
            for (int i = 0; i < docCount; i++)
            {
                int docId = docIds[i];
                totalScores[docId] = 0f;
                seenDocs[docId] = false;
                matchedTermCounts[docId] = 0;
                docIds[i] = 0;
            }
        }
    }

    private int ComputeCombinedFieldUnionDocFreq(CombinedFieldsQuery query, string term)
    {
        int total = 0;
        foreach (var reader in _readers)
        {
            var docs = new HashSet<int>();
            foreach (var field in query.Fields)
            {
                using var postings = reader.GetPostingsEnum(string.Concat(field, "\x00", term));
                while (postings.MoveNext())
                {
                    if (reader.IsLive(postings.DocId))
                        docs.Add(postings.DocId);
                }
            }

            total += docs.Count;
        }

        return total;
    }

    private void ExecuteRangeQuery(RangeQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        float score = query.Boost;
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var localCollector = collector;
        // A repeated field can match through several values: collect each document once (ADR065).
        HashSet<int>? collected = reader.HasNumericCompanionPoints(query.Field) ? [] : null;
        if (reader.VisitNumericRange(query.Field, query.Min, query.Max, (docId, value) =>
        {
            if (IsWithinRange(value, query.Min, query.Max, query.IncludeMin, query.IncludeMax)
                && (collected is null || collected.Add(docId)))
                localCollector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
        }))
        {
            collector = localCollector;
            return;
        }

        // A field that is only stored. Its numbers were written the same way whatever the machine's language.
        var fieldSet = new HashSet<string> { query.Field };
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (!reader.IsLive(docId))
                continue;

            var stored = reader.GetStoredFields(docId, fieldSet);
            if (stored.TryGetValue(query.Field, out var values) && values.Any(text => double.TryParse(
                    text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val)
                && IsWithinRange(val, query.Min, query.Max, query.IncludeMin, query.IncludeMax)))
                localCollector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
        }

        collector = localCollector;
    }

    private void ExecuteInt64RangeQuery(Int64RangeQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        float score = query.Boost;
        var localCollector = collector;
        HashSet<int>? collected = reader.HasInt64CompanionPoints(query.Field) ? [] : null;
        if (reader.VisitInt64Range(query.Field, query.Min, query.Max, (docId, value) =>
        {
            if (IsWithinRange(value, query.Min, query.Max, query.IncludeMin, query.IncludeMax)
                && (collected is null || collected.Add(docId)))
                localCollector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
        }))
        {
            collector = localCollector;
            return;
        }

        var intFieldSet = new HashSet<string> { query.Field };
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (!reader.IsLive(docId))
                continue;

            var stored = reader.GetStoredFields(docId, intFieldSet);
            if (stored.TryGetValue(query.Field, out var values) && values.Any(text => long.TryParse(
                    text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var val)
                && IsWithinRange(val, query.Min, query.Max, query.IncludeMin, query.IncludeMax)))
                localCollector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
        }

        collector = localCollector;
    }

    private static bool IsWithinRange<T>(
        T value,
        T min,
        T max,
        bool includeMin,
        bool includeMax)
        where T : IComparisonOperators<T, T, bool> =>
        (includeMin ? value >= min : value > min) &&
        (includeMax ? value <= max : value < max);

    private void ExecuteConstantScoreQuery(ConstantScoreQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        // Execute the inner query into a temporary collector, then replace scores.
        var innerCollector = new TopNCollector(Math.Max(reader.MaxDoc, 1));
        ExecuteQuery(query.Inner, reader, globalDFs, ref innerCollector);

        float constantScore = query.ConstantScore;
        constantScore *= query.Boost;

        foreach (var sd in innerCollector.ToTopDocs().ScoreDocs)
            collector.Collect(sd.DocId, ApplyFieldBoost(reader, sd.DocId - reader.DocBase, query.Field, constantScore));
    }

    private void ExecuteDisjunctionMaxQuery(DisjunctionMaxQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (query.Disjuncts.Count == 0) return;
        if (TryExecuteDisjunctionMaxTermQuery(query, reader, globalDFs, ref collector))
            return;

        // Collect per-docId: max score + all scores for tiebreaker
        var docScores = new Dictionary<int, (float Max, float OtherSum)>();

        foreach (var disjunct in query.Disjuncts)
        {
            var subCollector = new TopNCollector(Math.Max(reader.MaxDoc, 1));
            ExecuteQuery(disjunct, reader, globalDFs, ref subCollector);

            foreach (var sd in subCollector.ToTopDocs().ScoreDocs)
            {
                if (docScores.TryGetValue(sd.DocId, out var existing))
                {
                    if (sd.Score > existing.Max)
                        docScores[sd.DocId] = (sd.Score, existing.OtherSum + existing.Max);
                    else
                        docScores[sd.DocId] = (existing.Max, existing.OtherSum + sd.Score);
                }
                else
                {
                    docScores[sd.DocId] = (sd.Score, 0f);
                }
            }
        }

        float tieBreaker = query.TieBreakerMultiplier;
        float boost = query.Boost;
        foreach (var (docId, (max, otherSum)) in docScores)
        {
            float score = max + tieBreaker * otherSum;
            score *= boost;
            collector.Collect(docId, score);
        }
    }

    private bool TryExecuteDisjunctionMaxTermQuery(DisjunctionMaxQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        foreach (var disjunct in query.Disjuncts)
        {
            if (disjunct is not TermQuery)
                return false;
        }

        var maxScores = EnsureScratch(ref Scratch.PatternScores, reader.MaxDoc);
        var otherScores = EnsureScratch(ref Scratch.PatternScratchScores, reader.MaxDoc);
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var disjunct in query.Disjuncts)
            {
                var termQuery = (TermQuery)disjunct;
                var qualifiedTerm = termQuery.CachedQualifiedTerm ??= string.Concat(termQuery.Field, "\x00", termQuery.Term);
                using var postings = reader.GetPostingsEnum(qualifiedTerm);
                if (postings.IsExhausted)
                    continue;

                int docFreq = globalDFs.GetValueOrDefault((termQuery.Field, termQuery.Term), postings.DocFreq);
                float avgDocLength = Stats.GetAvgFieldLength(termQuery.Field);
                long collectionFreq = RequiresCollectionStatistics(termQuery.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, termQuery.Field);
                var fieldLengths = reader.GetFieldLengthsForQuery(termQuery.Field);
                reader.TryGetFieldBoosts(termQuery.Field, out var fieldBoosts);
                float termBoost = termQuery.Boost;

                while (postings.MoveNextUnchecked(out int docId, out int termFrequency))
                {
                    if (!reader.IsLive(docId))
                        continue;

                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    float score = ScoreTerm(
                        f1, f2, f3, termFrequency, docLength, termQuery.Field);
                    score *= termBoost;
                    score = ApplyFieldBoost(fieldBoosts, docId, score);

                    if (!seen[docId])
                    {
                        seen[docId] = true;
                        docIds[docCount++] = docId;
                        maxScores[docId] = score;
                        continue;
                    }

                    if (score > maxScores[docId])
                    {
                        otherScores[docId] += maxScores[docId];
                        maxScores[docId] = score;
                    }
                    else
                    {
                        otherScores[docId] += score;
                    }
                }
            }

            float tieBreaker = query.TieBreakerMultiplier;
            float queryBoost = query.Boost;
            int docBase = reader.DocBase;
            for (int i = 0; i < docCount; i++)
            {
                int docId = docIds[i];
                float score = maxScores[docId] + tieBreaker * otherScores[docId];
                score *= queryBoost;
                collector.Collect(docBase + docId, score);
            }

            return true;
        }
        finally
        {
            for (int i = 0; i < docCount; i++)
            {
                int docId = docIds[i];
                maxScores[docId] = 0f;
                otherScores[docId] = 0f;
                seen[docId] = false;
                docIds[i] = 0;
            }
        }
    }

    private void ExecuteFunctionScoreQuery(FunctionScoreQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (query.Inner is TermQuery tq)
        {
            ExecuteFunctionScoreForTermQuery(tq, query, reader, globalDFs, ref collector);
            return;
        }

        // Non-TermQuery inner: existing path
        var innerCollector = new TopNCollector(Math.Max(reader.MaxDoc, 1));
        ExecuteQuery(query.Inner, reader, globalDFs, ref innerCollector);
        var innerDocs = innerCollector.ToTopDocs();

        var source = PrepareValuesSource(query.ValuesSource);
        foreach (var sd in innerDocs.ScoreDocs)
        {
            if (source.TryGetValue(this, sd.DocId, sd.Score, out double value))
            {
                float combined = FunctionScoreQuery.Combine(sd.Score, value, query.Mode);
                collector.Collect(sd.DocId, combined * query.Boost);
            }
            else
            {
                collector.Collect(sd.DocId, sd.Score * query.Boost);
            }
        }
    }

    // A source is prepared once for this searcher, not for every segment. What it depends on never changes here.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Scoring.DoubleValuesSource, Lazy<Scoring.DoubleValuesSource>> _preparedSources = [];

    private Scoring.DoubleValuesSource PrepareValuesSource(Scoring.DoubleValuesSource source)
    {
        var prepared = _preparedSources.GetValue(source, original => new Lazy<Scoring.DoubleValuesSource>(() => original.Rewrite(this)
            ?? throw new InvalidOperationException("DoubleValuesSource.Rewrite() returned null.")));
        try
        {
            return prepared.Value;
        }
        catch
        {
            // The next search may try again.
            _preparedSources.Remove(source);
            throw;
        }
    }

    /// <summary>Single-pass FunctionScore execution for TermQuery inners.
    /// Ingests BM25, combines with the numeric field value, then feeds the top-N collector.</summary>
    private void ExecuteFunctionScoreForTermQuery(TermQuery tq, FunctionScoreQuery fsq,
        SegmentReader reader, Dictionary<(string Field, string Term), int> globalDFs,
        ref TopNCollector collector)
    {
        var qt = tq.CachedQualifiedTerm ??= string.Concat(tq.Field, "\x00", tq.Term);
        using var postings = reader.GetPostingsEnum(qt);

        // Use global DF for correct IDF in multi-segment indexes.
        int docFreq = globalDFs.GetValueOrDefault((tq.Field, tq.Term), postings.DocFreq);
        long globalCollectionFreq = RequiresCollectionStatistics(tq.Field)
            ? GetGlobalCollectionFreq(qt)
            : 0;
        float avgDocLength = Stats.GetAvgFieldLength(tq.Field);
        var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, globalCollectionFreq, tq.Field);
        float boost = tq.Boost;

        int docBase = reader.DocBase;
        bool hasDeletions = reader.HasDeletions;
        var fieldLengths = reader.GetFieldLengthsForQuery(tq.Field);
        NumericDocValuesColumn? numericValues = null;
        bool hasNumericDocValues = fsq.IsSimpleNumericField
            && reader.TryGetNumericDocValues(fsq.NumericField, out numericValues);
        var source = fsq.IsSimpleNumericField ? null : PrepareValuesSource(fsq.ValuesSource);

        while (postings.MoveNextUnchecked(out int docId, out int tf))
        {
            if (hasDeletions && !reader.IsLive(docId)) continue;

            int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                ? fieldLengths.Value.Span[docId] : 1;
            float score = ScoreTerm(f1, f2, f3, tf, docLength, tq.Field);
            if (boost != 1.0f) score *= boost;
            score = ApplyFieldBoost(reader, docId, tq.Field, score);

            // Modify the field-boosted BM25 score using the numeric doc value.
            if (hasNumericDocValues)
            {
                if (numericValues!.TryGetValue(docId, out double numericValue))
                    score = FunctionScoreQuery.Combine(score, numericValue, fsq.Mode);
            }
            else if (fsq.IsSimpleNumericField
                && reader.TryGetNumericValue(fsq.NumericField, docId, out double fieldValue))
            {
                score = FunctionScoreQuery.Combine(score, fieldValue, fsq.Mode);
            }
            else if (!fsq.IsSimpleNumericField
                && source!.TryGetValue(
                    this,
                    docBase + docId,
                    score,
                    out double sourceValue))
            {
                score = FunctionScoreQuery.Combine(score, sourceValue, fsq.Mode);
            }

            collector.Collect(docBase + docId, score * fsq.Boost);
        }
    }
}
