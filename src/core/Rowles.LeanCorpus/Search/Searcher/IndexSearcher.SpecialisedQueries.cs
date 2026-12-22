
using Rowles.LeanCorpus.Codecs.Fst;
using System.Numerics;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Codecs.PackedBkd;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Searcher.Internal;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Util;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Partial class containing specialised query execution methods (Prefix, Wildcard, Fuzzy, Range, Regex, etc.).
/// </summary>
public sealed partial class IndexSearcher
{
    [ThreadStatic] private static float[]? t_patternScores;
    [ThreadStatic] private static bool[]? t_patternSeen;
    [ThreadStatic] private static int[]? t_patternDocIds;
    [ThreadStatic] private static int[]? t_patternCounts;
    [ThreadStatic] private static float[]? t_patternScratchScores;
    [ThreadStatic] private static int[]? t_patternScratchDocIds;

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

        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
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
        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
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
        var frequencies = EnsureScratch(ref t_patternCounts, reader.MaxDoc);
        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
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

        var totalScores = EnsureScratch(ref t_patternScores, reader.MaxDoc);
        var seenDocs = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var matchedTermCounts = EnsureScratch(ref t_patternCounts, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
        var termPseudoFrequencies = EnsureScratch(ref t_patternScratchScores, reader.MaxDoc);
        var termDocIds = EnsureScratch(ref t_patternScratchDocIds, reader.MaxDoc);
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

        var fieldSet = new HashSet<string> { query.Field };
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (!reader.IsLive(docId))
                continue;

            if (reader.TryGetNumericValue(query.Field, docId, out var numericValue))
            {
                if (IsWithinRange(
                        numericValue, query.Min, query.Max, query.IncludeMin, query.IncludeMax))
                    collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
                continue;
            }

            var stored = reader.GetStoredFields(docId, fieldSet);
            if (stored.TryGetValue(query.Field, out var values) && values.Count > 0 && double.TryParse(values[0], out var val))
            {
                if (IsWithinRange(val, query.Min, query.Max, query.IncludeMin, query.IncludeMax))
                    localCollector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
            }
        }

        collector = localCollector;
    }

    private void ExecuteInt64RangeQuery(Int64RangeQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        float score = Math.Abs(query.Boost - 1.0f) > 1e-6f ? query.Boost : 1.0f;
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

            if (reader.TryGetInt64Value(query.Field, docId, out var int64Value))
            {
                if (IsWithinRange(
                        int64Value, query.Min, query.Max, query.IncludeMin, query.IncludeMax))
                    collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
                continue;
            }

            var stored = reader.GetStoredFields(docId, intFieldSet);
            if (stored.TryGetValue(query.Field, out var values) && values.Count > 0 && long.TryParse(values[0], out var val))
            {
                if (IsWithinRange(val, query.Min, query.Max, query.IncludeMin, query.IncludeMax))
                    localCollector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
            }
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

    private void ExecutePrefixQuery(PrefixQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector,
        Query? expansionKey = null)
    {
        bool hasShared = TryGetSharedExpansion(expansionKey ?? query, reader, out var shared);
        var qualifiedPrefix = $"{query.Field}\x00{query.Prefix}";
        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var scores = EnsureScratch(ref t_patternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            if (globalDFs.Count == 0 && !RequiresCollectionStatistics(query.Field))
            {
                IReadOnlyList<long> matchingOffsets = hasShared
                    ? SharedOffsets(shared)
                    : reader.GetTermOffsetsWithPrefix(qualifiedPrefix);
                if (matchingOffsets.Count == 0) return;

                foreach (var postingsOffset in matchingOffsets)
                {
                    using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                    if (postings.IsExhausted) continue;

                    var (f1, f2, f3) = ComputeTermFactors(postings.DocFreq, avgDocLength, 0, query.Field);
                    AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                        fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
                }

                CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
                return;
            }

            IReadOnlyList<(string Term, long Offset)> matchingTerms = hasShared
                ? shared
                : reader.GetTermsWithPrefix(qualifiedPrefix);
            if (matchingTerms.Count == 0) return;

            foreach (var (qualifiedTerm, postingsOffset) in matchingTerms)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                int docFreq = postings.DocFreq;
                if (globalDFs.Count > 0)
                {
                    var termPart = qualifiedTerm.AsSpan(query.Field.Length + 1).ToString();
                    docFreq = globalDFs.GetValueOrDefault((query.Field, termPart), docFreq);
                }
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);

                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    private void ExecuteWildcardQuery(WildcardQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (WildcardPattern.TryGetTrailingStarPrefix(query.Pattern, out var prefix))
        {
            var prefixQuery = new PrefixQuery(query.Field, prefix, query.MaximumExpansions) { Boost = query.Boost };
            ExecutePrefixQuery(prefixQuery, reader, globalDFs, ref collector, expansionKey: query);
            return;
        }

        // Extract leading literal prefix before the first wildcard to narrow FST subtree.
        // Only use prefix narrowing when the prefix is at least 2 characters. For 1-char
        // prefixes the FST subtree is too broad and the filtering overhead dominates.
        bool hasShared = TryGetSharedExpansion(query, reader, out var shared);
        var (leadingPrefix, suffixPattern) = WildcardPattern.SplitLeadingLiteral(query.Pattern);
        bool usePrefixNarrowing = leadingPrefix.Length >= 2;
        var fieldPrefix = usePrefixNarrowing
            ? $"{query.Field}\x00{leadingPrefix}"
            : $"{query.Field}\x00";
        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var scores = EnsureScratch(ref t_patternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            if (globalDFs.Count == 0 && !RequiresCollectionStatistics(query.Field))
            {
                IReadOnlyList<long> matchingOffsets;
                if (hasShared)
                {
                    matchingOffsets = SharedOffsets(shared);
                }
                else if (!usePrefixNarrowing)
                {
                    matchingOffsets = reader.GetTermOffsetsMatching(fieldPrefix, query.Pattern.AsSpan());
                }
                else
                {
                    matchingOffsets = reader.GetTermOffsetsMatchingWithPrefix(
                        query.Field, leadingPrefix, suffixPattern.AsSpan());
                }
                if (matchingOffsets.Count == 0) return;

                foreach (var postingsOffset in matchingOffsets)
                {
                    using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                    if (postings.IsExhausted) continue;
                    var (f1, f2, f3) = ComputeTermFactors(postings.DocFreq, avgDocLength, 0, query.Field);
                    AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                        fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
                }

                CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
                return;
            }

            IReadOnlyList<(string Term, long Offset)> matchingTerms;
            if (hasShared)
            {
                matchingTerms = shared;
            }
            else if (!usePrefixNarrowing)
            {
                matchingTerms = reader.GetTermsMatching(fieldPrefix, query.Pattern.AsSpan());
            }
            else
            {
                matchingTerms = reader.GetTermsMatchingWithPrefix(
                    query.Field, leadingPrefix, suffixPattern.AsSpan());
            }
            if (matchingTerms.Count == 0) return;

            foreach (var (qualifiedTerm, postingsOffset) in matchingTerms)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                int docFreq = postings.DocFreq;
                var termPart = qualifiedTerm.AsSpan(query.Field.Length + 1).ToString();
                docFreq = globalDFs.GetValueOrDefault((query.Field, termPart), docFreq);
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);

                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    private static long[] SharedOffsets(IReadOnlyList<(string Term, long Offset)> terms)
    {
        var offsets = new long[terms.Count];
        for (int i = 0; i < offsets.Length; i++)
            offsets[i] = terms[i].Offset;
        return offsets;
    }

    private void AccumulatePostingsScores(SegmentReader reader, PostingsEnum postings,
        float f1, float f2, float f3, string field,
        ReadOnlyMemory<int>? fieldLengths, float[]? fieldBoosts, float boost,
        float[] scores, bool[] seen, int[] docIds, ref int docCount)
    {
        while (postings.MoveNextUnchecked(out int docId, out int tf))
        {
            if (!reader.IsLive(docId)) continue;

            int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                ? fieldLengths.Value.Span[docId] : 1;
            float score = ScoreTerm(f1, f2, f3, tf, docLength, field);
            score *= boost;
            score = ApplyFieldBoost(fieldBoosts, docId, score);
            if (!seen[docId])
            {
                seen[docId] = true;
                docIds[docCount++] = docId;
            }
            scores[docId] += score;
        }
    }

    private static void CollectAccumulatedScores(float[] scores, int[] docIds, int docCount, int docBase,
        ref TopNCollector collector)
    {
        for (int i = 0; i < docCount; i++)
        {
            int docId = docIds[i];
            collector.Collect(docBase + docId, scores[docId]);
        }
    }

    private static void ClearAccumulatedScores(float[] scores, bool[] seen, int[] docIds, int docCount)
    {
        for (int i = 0; i < docCount; i++)
        {
            int docId = docIds[i];
            scores[docId] = 0;
            seen[docId] = false;
            docIds[i] = 0;
        }
    }
    /// <summary>
    /// Extracts the literal characters every whole-term match must start with (ADR048). Walks the
    /// pattern from the start, skipping a leading <c>^</c>, and collects literal characters and
    /// escaped punctuation until a metacharacter. A literal followed by a quantifier is optional, so
    /// it is not part of the prefix; an escaped letter or digit is a class such as <c>\d</c>, so it
    /// ends the prefix; and any alternation makes the prefix unsafe, so none is returned.
    /// </summary>
    private static bool TryGetRegexLiteralPrefix(string pattern, out string prefix)
    {
        prefix = string.Empty;
        if (string.IsNullOrEmpty(pattern) || pattern.Contains('|'))
            return false;

        int index = pattern[0] == '^' ? 1 : 0;
        var literals = new System.Text.StringBuilder();
        while (index < pattern.Length)
        {
            char c = pattern[index];
            char literal;
            int width;
            if (c == '\\')
            {
                if (index + 1 >= pattern.Length || char.IsLetterOrDigit(pattern[index + 1]))
                    break;
                literal = pattern[index + 1];
                width = 2;
            }
            else if (c is '.' or '*' or '+' or '?' or '[' or '(' or '{' or '$' or ')' or ']' or '}')
            {
                break;
            }
            else
            {
                literal = c;
                width = 1;
            }

            int next = index + width;
            if (next < pattern.Length && pattern[next] is '*' or '+' or '?' or '{')
                break;
            literals.Append(literal);
            index = next;
        }

        prefix = literals.ToString();
        return prefix.Length > 0;
    }

    /// <summary>
    /// The literal-prefix and contains routes are exact only for the default matching rules;
    /// options such as case-insensitive matching take the general route.
    /// </summary>
    private static bool UsesDefaultRegexMatching(System.Text.RegularExpressions.Regex regex)
        => (regex.Options & ~(System.Text.RegularExpressions.RegexOptions.CultureInvariant |
                              System.Text.RegularExpressions.RegexOptions.ExplicitCapture)) == 0;

    private static bool TryGetSimpleContainsRegexLiteral(string pattern, out string literal)
    {
        literal = string.Empty;
        if (pattern.Length <= 4 || !pattern.StartsWith(".*", StringComparison.Ordinal) ||
            !pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = pattern.AsSpan(2, pattern.Length - 4);
        if (candidate.Length == 0)
            return false;

        for (int i = 0; i < candidate.Length; i++)
        {
            char c = candidate[i];
            // A line feed in the literal would need the regex's line-terminator rule around it, so
            // such patterns take a verified route.
            if (c > 0x7F || c is '.' or '*' or '+' or '?' or '[' or '(' or '{' or '|' or '\\' or '^' or '$' or '\n')
                return false;
        }

        literal = candidate.ToString();
        return true;
    }

    private void ExecuteFuzzyQuery(FuzzyQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        var fieldPrefix = $"{query.Field}\x00";
        var matchingTerms = CurrentFuzzyQueryExecutionContext?.GetMatches(query, reader)
            ?? reader.GetFuzzyMatches(
                fieldPrefix,
                query.Term.AsSpan(),
                query.MaxEdits,
                query.MaxExpansions,
                _config.UseFuzzyExpansionCache);
        if (matchingTerms.Count == 0) return;

        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var scores = EnsureScratch(ref t_patternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var (qualifiedTerm, postingsOffset, distance) in matchingTerms)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                float distanceFactor = 1.0f - ((float)distance / (query.MaxEdits + 1));
                int docFreq = postings.DocFreq;
                if (globalDFs.Count > 0)
                {
                    var termStr = qualifiedTerm.AsSpan(query.Field.Length + 1).ToString();
                    docFreq = globalDFs.GetValueOrDefault((query.Field, termStr), docFreq);
                }
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);

                while (postings.MoveNextUnchecked(out int docId, out int tf))
                {
                    if (!reader.IsLive(docId)) continue;

                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    float score = ScoreTerm(
                        f1, f2, f3, tf, docLength, query.Field) * distanceFactor;
                    score *= boost;
                    score = ApplyFieldBoost(fieldBoosts, docId, score);
                    if (!seen[docId])
                    {
                        seen[docId] = true;
                        docIds[docCount++] = docId;
                    }
                    scores[docId] += score;
                }
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    private void ExecuteTermRangeQuery(TermRangeQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        var fieldPrefix = $"{query.Field}\x00";
        var matchingTerms = reader.GetTermsInRange(fieldPrefix, query.LowerTerm, query.UpperTerm,
            query.IncludeLower, query.IncludeUpper);
        if (matchingTerms.Count == 0) return;

        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);

        foreach (var (qualifiedTerm, postingsOffset) in matchingTerms)
        {
            using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
            if (postings.IsExhausted) continue;

            var termPart = qualifiedTerm.AsSpan(query.Field.Length + 1).ToString();
            int docFreq = globalDFs.GetValueOrDefault((query.Field, termPart), postings.DocFreq);
            long collectionFreq = RequiresCollectionStatistics(query.Field)
                ? GetGlobalCollectionFreq(qualifiedTerm)
                : 0;
            var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);

            while (postings.MoveNextUnchecked(out int docId, out int tf))
            {
                if (!reader.IsLive(docId)) continue;

                int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                    ? fieldLengths.Value.Span[docId] : 1;
                float score = ScoreTerm(f1, f2, f3, tf, docLength, query.Field);
                score *= boost;
                score = ApplyFieldBoost(fieldBoosts, docId, score);
                collector.Collect(docBase + docId, score);
            }
        }
    }

    private void ExecuteRegexpQuery(RegexpQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        var fieldPrefix = $"{query.Field}\x00";
        var regex = query.CompiledRegex;

        // Admission or global statistics already walked this reader: verify and score those terms.
        if (TryGetSharedExpansion(query, reader, out var shared))
        {
            if (shared.Count > 0)
                ExecuteRegexpFromCandidates(query, reader, globalDFs, ref collector, shared, fieldPrefix, regex);
            return;
        }

        // Fast path: literal-contains pattern (e.g. .*nation.*)
        if (UsesDefaultRegexMatching(regex) && TryGetSimpleContainsRegexLiteral(query.Pattern, out var literal))
        {
            if (globalDFs.Count == 0 && !RequiresCollectionStatistics(query.Field))
            {
                ExecuteRegexpContainsQuery(query, reader, fieldPrefix, literal, ref collector);
                return;
            }

            // Across segments the contains walk also returns each term, so it can score with the
            // global document frequency without a regex scan of the whole dictionary.
            ExecuteRegexpFromCandidates(query, reader, globalDFs, ref collector,
                reader.GetTermsContaining(fieldPrefix, literal), fieldPrefix, regex);
            return;
        }

        // Fast path: prefix-literal extraction (e.g. gov.*ment → prefix "gov", mark.* → prefix "mark")
        // Enumerate only the FST subtree matching the literal prefix, then regex-verify each term.
        if (UsesDefaultRegexMatching(regex) && TryGetRegexLiteralPrefix(query.Pattern, out var prefix) && prefix.Length >= 1)
        {
            var qualifiedPrefix = string.Concat(fieldPrefix, prefix);
            var candidateTerms = reader.GetTermsWithPrefix(qualifiedPrefix);
            ExecuteRegexpFromCandidates(query, reader, globalDFs, ref collector, candidateTerms, fieldPrefix, regex);
            return;
        }

        // Fallback: full FST enumeration with regex filter (expensive, only for complex patterns).
        var matchingTerms = reader.GetTermsMatchingRegex(fieldPrefix, regex);
        if (matchingTerms.Count == 0) return;
        ExecuteRegexpFromCandidates(query, reader, globalDFs, ref collector, matchingTerms, fieldPrefix, regex);
    }

    private void ExecuteRegexpFromCandidates(RegexpQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs,
        ref TopNCollector collector,
        IReadOnlyList<(string Term, long Offset)> candidates,
        string fieldPrefix,
        System.Text.RegularExpressions.Regex regex)
    {
        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        // Accumulate per document, as the prefix route does (ADR048): a document matching several
        // terms is collected once with its scores summed, so TotalHits counts unique documents.
        var scores = EnsureScratch(ref t_patternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var (qualifiedTerm, postingsOffset) in candidates)
            {
                // Verify the term matches the whole-term regex.
                var bareTerm = qualifiedTerm.AsSpan(fieldPrefix.Length);
                if (!regex.IsMatch(bareTerm))
                    continue;

                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                int docFreq = GlobalDocFreq(globalDFs, query.Field, qualifiedTerm, postings.DocFreq);
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);
                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    /// <summary>
    /// The document frequency to score an expanded term with: the precomputed global value when the
    /// search spans several segments, otherwise the segment's own, which is then global (ADR048).
    /// </summary>
    private static int GlobalDocFreq(
        Dictionary<(string Field, string Term), int> globalDFs, string field, string qualifiedTerm, int segmentDocFreq)
    {
        if (globalDFs.Count == 0)
            return segmentDocFreq;
        return globalDFs.TryGetValue((field, qualifiedTerm[(field.Length + 1)..]), out int docFreq) ? docFreq : segmentDocFreq;
    }

    private void ExecuteRegexpContainsQuery(RegexpQuery query, SegmentReader reader, string fieldPrefix,
        string literal, ref TopNCollector collector)
    {
        // Under default options '.' does not match '\n', so an anchored '.*literal.*' rejects any term
        // with a line feed outside the literal, and the literal has none. Skipping those terms keeps
        // this unverified route equal to the verified ones.
        var matchingOffsets = reader.GetTermOffsetsContaining(fieldPrefix, literal.AsSpan(), skipLineFeedTerms: true);
        if (matchingOffsets.Count == 0) return;

        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var scores = EnsureScratch(ref t_patternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var postingsOffset in matchingOffsets)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                var (f1, f2, f3) = ComputeTermFactors(postings.DocFreq, avgDocLength, 0, query.Field);
                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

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

        var maxScores = EnsureScratch(ref t_patternScores, reader.MaxDoc);
        var otherScores = EnsureScratch(ref t_patternScratchScores, reader.MaxDoc);
        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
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

    /// <summary>
    /// Discovers one segment's candidates for <paramref name="query"/> into <paramref name="collector"/>,
    /// using the segment's graph, filter and oversampling strategy. Preparation runs this for every
    /// segment into one collector of capacity <see cref="VectorQuery.TopK"/>, which selects the global set.
    /// </summary>
    private void CollectVectorCandidates(
        VectorQuery query,
        SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs,
        VectorPreparationScratch scratch,
        ref TopNCollector collector)
    {
        if (!reader.HasVectors) return;

        var fieldInfo = reader.Info.VectorFields.FirstOrDefault(f => f.FieldName == query.Field);
        if (fieldInfo is null) return;
        ValidateVectorQueryDimension(query, fieldInfo.Dimension);

        // A zero query has no direction, so cosine is undefined and it matches nothing on any field.
        // No segment is searched and no route is recorded.
        if (scratch.UnitQuery.Length == 0)
            return;

        int docBase = reader.DocBase;

        // Resolve filter (if any) to a docId bitmap and choose a strategy.
        Util.RoaringBitmap? filterBitmap = null;
        if (query.Filter is not null)
        {
            filterBitmap = ExecuteFilterToBitmap(query.Filter, reader, globalDFs);
            if (filterBitmap.Cardinality == 0)
            {
                // Every segment of a Float32 field records exactly one route; an empty filter is the
                // most selective filter, answered without reading a vector.
                if (fieldInfo is { HasGraph: true, Quantisation: VectorQuantisation.None })
                    RecordVectorRoute(query, reader, Diagnostics.VectorSearchRoute.ExactSelectiveFilter);
                else
                    RecordExactRouteWithoutGraph(query, reader, fieldInfo);
                return;
            }
        }

        Util.IBitSet? queryFilterMask = filterBitmap is null
            ? null
            : new Util.RoaringBitmapBitSet(filterBitmap);
        Util.IBitSet? liveAwareMask = reader.HasDeletions
            ? new LiveDocsPostFilterMask(reader, queryFilterMask)
            : queryFilterMask;

        bool usesHistoricalBbqGraph = fieldInfo.Quantisation == VectorQuantisation.BBQ;
        bool retiredGraphIgnored = fieldInfo.HasHnsw && !usesHistoricalBbqGraph;
        var graph = usesHistoricalBbqGraph ? reader.GetHnswGraph(query.Field) : null;
        bool hasGraph = graph is not null && graph.NodeCount > 0;
        int availableCandidates = hasGraph ? graph!.NodeCount : reader.MaxDoc;
        bool isBbqV3 = reader.UsesBbqOsq(query.Field);
        int shortlistSize = query.GetShortlistSize(availableCandidates, isBbqV3);
        int efSearch = hasGraph ? query.GetEffectiveEfSearch(graph!.NodeCount, isBbqV3) : query.EfSearch;

        // The query vector, and its unit form for normalised fields, computed once per query.
        var queryVec = query.QueryVector;
        float[]? normalisedQuery = fieldInfo.Normalised ? scratch.UnitQuery : null;

        // Float32 vector graph (ADR052). Any fallback continues to the exact route below.
        if (fieldInfo is { HasGraph: true, Quantisation: VectorQuantisation.None }
            && TryCollectFromVectorGraph(query, reader, fieldInfo, filterBitmap, liveAwareMask, docBase, scratch, ref collector))
            return;

        // Filter strategy selection.
        if (filterBitmap is not null && hasGraph)
        {
            int liveCount = reader.MaxDoc;
            int matched = filterBitmap.Cardinality;
            double selectivity = liveCount > 0 ? (double)matched / liveCount : 1.0;

            // Highly selective: brute-force scan only matched docs (cheaper than graph traversal).
            if (matched < 64 || selectivity < 0.005)
            {
                int scannedVectors = BruteForceFilter(query, reader, filterBitmap, queryVec, docBase, scratch, ref collector);
                VectorMetrics?.RecordHnswSelectiveFilterScan(scannedVectors);
                return;
            }

            // Moderately selective: pre-filter via allow-list.
            // Loose: post-filter with retry.
            var bitset = liveAwareMask!;
            var options = selectivity < 0.05
                ? new HnswSearchOptions
                {
                    Ef = efSearch,
                    TopK = shortlistSize,
                    AllowList = bitset,
                }
                : new HnswSearchOptions
                {
                    Ef = efSearch,
                    TopK = shortlistSize,
                    PostFilterMask = bitset,
                };

            float[] searchVec = PrepareVectorGraphQuery(query, queryVec, normalisedQuery);
            var hnswSw = System.Diagnostics.Stopwatch.StartNew();
            var shortlist = graph!.Search(searchVec, options.ToTraversalOptions(), out var stats);
            hnswSw.Stop();
            VectorMetrics?.RecordHnswSearch(
                hnswSw.Elapsed,
                stats.NodesVisited,
                stats.ScannedVectors,
                stats.UsedExhaustiveFallback);
            foreach (var hit in shortlist)
            {
                if (!reader.IsLive(hit.DocId)) continue;
                var docVector = reader.GetVector(query.Field, hit.DocId);
                if (docVector is null || docVector.Length == 0) continue;
                float similarity = VectorQuery.CosineSimilarity(queryVec, docVector);
                similarity = ApplyVectorQueryBoost(query, similarity);
                similarity = ApplyFieldBoost(reader, hit.DocId, query.Field, similarity);
                collector.Collect(docBase + hit.DocId, similarity);
            }
            return;
        }

        // No filter, but HNSW present: two-phase search.
        if (hasGraph)
        {
            var options = new HnswSearchOptions
            {
                Ef = efSearch,
                TopK = shortlistSize,
                PostFilterMask = liveAwareMask,
            };
            float[] searchVec = PrepareVectorGraphQuery(query, queryVec, normalisedQuery);
            var hnswSw = System.Diagnostics.Stopwatch.StartNew();
            var shortlist = graph!.Search(searchVec, options.ToTraversalOptions(), out var stats);
            hnswSw.Stop();
            VectorMetrics?.RecordHnswSearch(
                hnswSw.Elapsed,
                stats.NodesVisited,
                stats.ScannedVectors,
                stats.UsedExhaustiveFallback);
            if (shortlist.Count == 0) return;
            foreach (var hit in shortlist)
            {
                if (!reader.IsLive(hit.DocId)) continue;
                var docVector = reader.GetVector(query.Field, hit.DocId);
                if (docVector is null || docVector.Length == 0) continue;
                float similarity = VectorQuery.CosineSimilarity(queryVec, docVector);
                similarity = ApplyVectorQueryBoost(query, similarity);
                similarity = ApplyFieldBoost(reader, hit.DocId, query.Field, similarity);
                collector.Collect(docBase + hit.DocId, similarity);
            }
            return;
        }

        // Flat-scan fallback (with optional filter).
        if (filterBitmap is not null)
        {
            int scannedVectors = BruteForceFilter(query, reader, filterBitmap, queryVec, docBase, scratch, ref collector);
            VectorMetrics?.RecordVectorExactScan(scannedVectors, retiredGraphIgnored);
            RecordExactRouteWithoutGraph(query, reader, fieldInfo);
            return;
        }

        int exactScannedVectors = 0;
        // The pin (nested under the caller's segment query lease when there is one) keeps each
        // borrowed vector span mapped until it has been scored. No span outlives this method.
        using var vectorPin = reader.AcquireQueryLease();
        Span<float> buffer = scratch.Buffer(fieldInfo.Dimension);
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (!reader.IsLive(docId)) continue;
            var docVector = reader.BorrowPinnedVector(query.Field, docId, buffer);
            if (docVector.IsEmpty) continue;
            float similarity = VectorQuery.CosineSimilarity(queryVec, docVector);
            similarity = ApplyVectorQueryBoost(query, similarity);
            similarity = ApplyFieldBoost(reader, docId, query.Field, similarity);
            collector.Collect(docBase + docId, similarity);
            exactScannedVectors++;
        }
        VectorMetrics?.RecordVectorExactScan(exactScannedVectors, retiredGraphIgnored);
        RecordExactRouteWithoutGraph(query, reader, fieldInfo);
    }

    /// <summary>Records <see cref="Diagnostics.VectorSearchRoute.ExactNoGraph"/> for a Float32 field without a graph.</summary>
    private void RecordExactRouteWithoutGraph(VectorQuery query, SegmentReader reader, VectorFieldInfo fieldInfo)
    {
        if (fieldInfo is { HasGraph: false, Quantisation: VectorQuantisation.None })
            RecordVectorRoute(query, reader, Diagnostics.VectorSearchRoute.ExactNoGraph);
    }

    /// <summary>
    /// Selects this segment's candidates through its Float32 vector graph and rescores them with the
    /// exact scorer over the stored vectors, so graph and exact routes return identical scores for a
    /// document. Returns false, having recorded the reason, when the exact route must run instead.
    /// </summary>
    private bool TryCollectFromVectorGraph(
        VectorQuery query,
        SegmentReader reader,
        VectorFieldInfo fieldInfo,
        Util.RoaringBitmap? filterBitmap,
        Util.IBitSet? eligibleMask,
        int docBase,
        VectorPreparationScratch scratch,
        ref TopNCollector collector)
    {
        // The graph ranks by cosine alone; a score that is not monotonic in cosine needs every vector.
        if (query.Boost <= 0f || reader.TryGetFieldBoosts(query.Field, out _))
        {
            RecordVectorRoute(query, reader, Diagnostics.VectorSearchRoute.ExactScoreTransform);
            return false;
        }

        var graph = reader.GetPinnedVectorGraph(query.Field, out var vectors, out string? unavailableReason);
        if (graph is null || vectors is null || graph.NodeCount == 0)
        {
            RecordVectorRoute(query, reader, unavailableReason is null
                ? Diagnostics.VectorSearchRoute.ExactNoGraph
                : Diagnostics.VectorSearchRoute.ExactGraphUnavailable);
            return false;
        }

        int shortlist = query.GetShortlistSize(graph.NodeCount);
        int eligibleUpperBound = filterBitmap is null ? graph.NodeCount : Math.Min(filterBitmap.Cardinality, graph.NodeCount);
        int selectiveThreshold = Math.Max(SelectiveFilterMinimum, (int)(SelectiveFilterFraction * reader.MaxDoc));
        if (filterBitmap is not null && (eligibleUpperBound < selectiveThreshold || eligibleUpperBound <= shortlist))
        {
            RecordVectorRoute(query, reader, Diagnostics.VectorSearchRoute.ExactSelectiveFilter);
            return false;
        }

        // Never empty here: the caller returns early for a zero query.
        float[] unitQuery = scratch.UnitQuery;

        int ef = query.GetEffectiveEfSearch(graph.NodeCount);
        // A graph evaluation costs about 1.2-1.4x one vector of the exact scan (random access, heap
        // and visited-set work). Stopping at a third of the eligible count means a traversal that
        // completes costs at most about 0.45x the exact scan, the 2x speed-up ADR052 qualifies
        // against, while one that exhausts the budget and falls back costs at most about 1.45x
        // exact. A traversal that would almost certainly exhaust it is not started (below). The ef
        // floor lets small segments converge and the slack covers the upper-level descent.
        long budget = Math.Max(GraphBudgetEfMultiplier * (long)ef, eligibleUpperBound / GraphBudgetEligibleDivisor)
            + 64L * (graph.MaxLevel + 1);

        // A beam that must hold ef eligible results evaluates at least ef / selectivity nodes, and
        // measured traversals evaluated 9-34 times that. Below the observed minimum, the estimate
        // is optimistic: it only skips traversals that would almost certainly exhaust the budget.
        // Level zero never evaluates a node twice, so the estimate is capped at the node count.
        double selectivity = Math.Max(eligibleUpperBound, 1) / (double)graph.NodeCount;
        double predicted = Math.Min(GraphPredictedEvaluationsPerEf * ef / selectivity, graph.NodeCount);
        if (predicted > budget)
        {
            RecordVectorRoute(query, reader, Diagnostics.VectorSearchRoute.ExactBudgetPredicted);
            return false;
        }

        var hits = new List<Codecs.Hnsw.VectorGraphHit>(shortlist);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var stats = graph.Search(unitQuery, new VectorReaderSource(vectors), shortlist, ef, eligibleMask, budget, hits);
        stopwatch.Stop();

        Diagnostics.VectorSearchRoute? fallback = stats.BudgetExceeded
            ? Diagnostics.VectorSearchRoute.ExactBudgetExceeded
            : hits.Count < shortlist ? Diagnostics.VectorSearchRoute.ExactUnderfilled : null;
        // scannedVectors counts exhaustive vectors only; a fallback's exact scan is recorded by the
        // exact route itself, so the traversal reports none.
        VectorMetrics?.RecordHnswSearch(stopwatch.Elapsed, stats.NodesVisited, scannedVectors: 0, fallback is not null);
        if (fallback is { } route)
        {
            VectorMetrics?.RecordVectorGraphWastedTraversal(stopwatch.Elapsed, stats.DistanceEvaluations);
            RecordVectorRoute(query, reader, route);
            return false;
        }

        Span<float> buffer = scratch.Buffer(fieldInfo.Dimension);
        var queryVector = query.QueryVector;
        foreach (var hit in hits)
        {
            if (!reader.IsLive(hit.DocId)) continue;
            var docVector = reader.BorrowPinnedVector(query.Field, hit.DocId, buffer);
            if (docVector.IsEmpty) continue;
            float similarity = VectorQuery.CosineSimilarity(queryVector, docVector);
            similarity = ApplyVectorQueryBoost(query, similarity);
            similarity = ApplyFieldBoost(reader, hit.DocId, query.Field, similarity);
            collector.Collect(docBase + hit.DocId, similarity);
        }

        RecordVectorRoute(query, reader, Diagnostics.VectorSearchRoute.Graph);
        return true;
    }

    // Filters that leave fewer eligible documents than this go straight to an exact scan.
    private const int SelectiveFilterMinimum = 64;
    private const double SelectiveFilterFraction = 0.005;
    private const long GraphBudgetEfMultiplier = 4;
    private const long GraphBudgetEligibleDivisor = 3;
    private const double GraphPredictedEvaluationsPerEf = 8;

    // Captures per-segment routes of the query being explained while Explain prepares its set.
    // Vector queries nested in its filter record their own routes elsewhere and are not captured.
    [ThreadStatic] private static VectorRouteCapture? t_vectorRouteCapture;

    internal sealed class VectorRouteCapture(VectorQuery query)
    {
        internal VectorQuery Query { get; } = query;
        internal Dictionary<SegmentReader, Diagnostics.VectorSearchRoute> Routes { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private void RecordVectorRoute(VectorQuery query, SegmentReader reader, Diagnostics.VectorSearchRoute route)
    {
        VectorMetrics?.RecordVectorSearchRoute(route);
        if (t_vectorRouteCapture is { } capture && ReferenceEquals(capture.Query, query))
            capture.Routes[reader] = route;
    }

    /// <summary>
    /// Per-preparation state shared by every segment of one vector query (ADR049 preparation): the
    /// unit query vector, normalised once, and a dimension-sized scoring buffer. Preparation visits
    /// segments sequentially, so this is single-threaded.
    /// </summary>
    internal sealed class VectorPreparationScratch(VectorQuery query)
    {
        private float[]? _unitQuery;
        private float[]? _buffer;

        /// <summary>The unit-length query vector, or an empty array for a zero query.</summary>
        internal float[] UnitQuery
        {
            get
            {
                if (_unitQuery is null)
                {
                    var unit = (float[])query.QueryVector.Clone();
                    _unitQuery = Rowles.LeanCorpus.Search.Simd.SimdVectorOps.NormaliseInPlace(unit) ? unit : [];
                }
                return _unitQuery;
            }
        }

        /// <summary>A reusable buffer for vectors that cannot be borrowed.</summary>
        internal float[] Buffer(int dimension)
            => _buffer is { } buffer && buffer.Length == dimension ? buffer : _buffer = new float[dimension];
    }

    /// <summary>Search metrics, or null while <see cref="Explain(VectorQuery, int)"/> prepares a selected set.</summary>
    private Diagnostics.IMetricsCollector? VectorMetrics => t_suppressVectorSearchMetrics ? null : _config.Metrics;

    private int BruteForceFilter(
        VectorQuery query,
        SegmentReader reader,
        Util.RoaringBitmap filterBitmap,
        float[] queryVec,
        int docBase,
        VectorPreparationScratch scratch,
        ref TopNCollector collector)
    {
        int scannedVectors = 0;
        // See the unfiltered flat scan: borrowed spans never outlive this pin.
        using var vectorPin = reader.AcquireQueryLease();
        Span<float> buffer = scratch.Buffer(query.QueryVector.Length);
        // Visit only the filter's members, in ascending document order so tie ordering is unchanged.
        int maxDoc = reader.MaxDoc;
        foreach (int docId in filterBitmap)
        {
            if ((uint)docId >= (uint)maxDoc) break;
            if (!reader.IsLive(docId)) continue;
            var docVector = reader.BorrowPinnedVector(query.Field, docId, buffer);
            if (docVector.IsEmpty) continue;
            float similarity = VectorQuery.CosineSimilarity(queryVec, docVector);
            similarity = ApplyVectorQueryBoost(query, similarity);
            similarity = ApplyFieldBoost(reader, docId, query.Field, similarity);
            collector.Collect(docBase + docId, similarity);
            scannedVectors++;
        }
        return scannedVectors;
    }

    private Util.RoaringBitmap ExecuteFilterToBitmap(
        Query filter,
        SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs)
    {
        int cap = Math.Max(reader.MaxDoc, 1);
        var inner = new TopNCollector(cap);

        // Execute the filter query. ExecuteQuery adds reader.DocBase to produce
        // global doc IDs; subtract it back to recover segment-local IDs for the bitmap.
        int docBase = reader.DocBase;
        ExecuteQuery(filter, reader, globalDFs, ref inner);

        var bitmap = new Util.RoaringBitmap();
        var topDocs = inner.ToTopDocs();
        foreach (var sd in topDocs.ScoreDocs)
            bitmap.Add(sd.DocId - docBase);
        return bitmap;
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

        int docBase = reader.DocBase;
        foreach (var sd in innerDocs.ScoreDocs)
        {
            if (query.ValuesSource.TryGetValue(this, sd.DocId, sd.Score, out double value))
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
                && fsq.ValuesSource.TryGetValue(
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

    private void ExecuteGeoBoundingBoxQuery(GeoBoundingBoxQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (!TryCreateGeoBounds(query.MinLat, query.MaxLat, query.MinLon, query.MaxLon, out GeoQueryBounds bounds))
            return;

        SpatialPointFieldResolution resolution = SpatialPointFieldCompatibility.Resolve(reader, query.Field);
        if (resolution is not (SpatialPointFieldResolution.GeoPoint or SpatialPointFieldResolution.LegacyGeo))
            return;

        bool hasPackedField = SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
            reader, query.Field, SpatialFieldKind.GeoPoint, out _);
        var matched = new RoaringBitmap();
        var documentIds = new List<int>();

        if (hasPackedField)
            CollectPackedGeoBounds(reader, query.Field, bounds, matched, documentIds);

        // A merge may place pre-packed and packed documents in one segment. Scan the
        // legacy fields only when the exact point DocValues do not cover every document.
        if (resolution == SpatialPointFieldResolution.LegacyGeo
            || !hasPackedField
            || !reader.HasBinaryDocValuesForEveryDocument(GeoPointDocValues.GetFieldName(query.Field)))
            CollectLegacyGeoBounds(reader, query.Field, bounds, matched, documentIds, hasPackedField);
        CollectGeoMatches(
            reader,
            query.Field,
            bounds,
            documentIds,
            query.Boost,
            useExactGeoDocValues: resolution == SpatialPointFieldResolution.GeoPoint,
            ref collector);
    }

    private void ExecuteGeoDistanceQuery(GeoDistanceQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (!TryCreateGeoDistanceBounds(query, out GeoQueryBounds bounds))
            return;

        SpatialPointFieldResolution resolution = SpatialPointFieldCompatibility.Resolve(reader, query.Field);
        if (resolution is not (SpatialPointFieldResolution.GeoPoint or SpatialPointFieldResolution.LegacyGeo))
            return;

        string latField = query.Field + "_lat";
        string lonField = query.Field + "_lon";
        if (HasSingleValuedPackedGeoField(reader, query.Field)
            && reader.HasNumericField(latField)
            && reader.HasNumericField(lonField))
        {
            int fastDocBase = reader.DocBase;
            float fastScore = query.Boost;
            foreach (var (docId, latitude) in reader.GetNumericRange(
                         latField, bounds.MinimumLatitude, bounds.MaximumLatitude))
            {
                if (!reader.IsLive(docId)
                    || !reader.TryGetNumericValue(lonField, docId, out double longitude)
                    || !bounds.ContainsLongitude(longitude)
                    || GeoEncodingUtils.HaversineDistance(
                        query.CentreLat, query.CentreLon, latitude, longitude) > query.RadiusMetres)
                    continue;

                collector.Collect(
                    fastDocBase + docId,
                    ApplyFieldBoost(reader, docId, query.Field, fastScore));
            }

            return;
        }

        bool hasPackedField = SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
            reader, query.Field, SpatialFieldKind.GeoPoint, out _);
        var matched = new RoaringBitmap();
        var documentIds = new List<int>();

        if (hasPackedField)
            CollectPackedGeoBounds(reader, query.Field, bounds, matched, documentIds);

        bool hasLegacyGeoDocuments = resolution == SpatialPointFieldResolution.LegacyGeo
            || !hasPackedField
            || !reader.HasBinaryDocValuesForEveryDocument(GeoPointDocValues.GetFieldName(query.Field));
        if (hasLegacyGeoDocuments)
            CollectLegacyGeoBounds(reader, query.Field, bounds, matched, documentIds, hasPackedField);

        int docBase = reader.DocBase;
        float score = query.Boost;
        string exactField = GeoPointDocValues.GetFieldName(query.Field);
        bool singleValuedPackedField = hasPackedField
            && reader.TryGetPackedBkdFieldMetadata(query.Field, out PackedBkdFieldMetadata metadata)
            && metadata.PointCount == metadata.DocumentCount;
        bool useNumericDocValues = singleValuedPackedField && !hasLegacyGeoDocuments;
        // This pin (nested under the caller's segment query lease when there is one) keeps the
        // column and its mapped input valid for the loop.
        using var columnPin = reader.AcquireQueryLease();
        reader.TryGetPinnedBinaryDocValuesColumn(exactField, out var exactColumn);
        foreach (int docId in documentIds)
        {
            if (!reader.IsLive(docId))
                continue;

            double minimumDistance = double.PositiveInfinity;
            if (resolution == SpatialPointFieldResolution.LegacyGeo
                && reader.TryGetNumericValue(latField, docId, out double legacyLatitude)
                && reader.TryGetNumericValue(lonField, docId, out double legacyLongitude))
            {
                minimumDistance = GeoEncodingUtils.HaversineDistance(
                    query.CentreLat, query.CentreLon, legacyLatitude, legacyLongitude);
            }
            else if (resolution == SpatialPointFieldResolution.GeoPoint
                && useNumericDocValues
                && reader.TryGetNumericValue(latField, docId, out double numericLatitude)
                && reader.TryGetNumericValue(lonField, docId, out double numericLongitude))
            {
                minimumDistance = GeoEncodingUtils.HaversineDistance(
                    query.CentreLat, query.CentreLon, numericLatitude, numericLongitude);
            }
            else if (resolution == SpatialPointFieldResolution.GeoPoint
                && exactColumn is not null
                && exactColumn.GetValueRange(docId, out int firstValue) is int valueCount and > 0)
            {
                for (int valueIndex = firstValue; valueIndex < firstValue + valueCount; valueIndex++)
                {
                    DecodeGeoPoint(exactColumn, valueIndex, query.Field, out double latitude, out double longitude);
                    double distance = GeoEncodingUtils.HaversineDistance(
                        query.CentreLat, query.CentreLon, latitude, longitude);
                    if (distance < minimumDistance)
                        minimumDistance = distance;
                }
            }
            else if (reader.TryGetNumericValue(latField, docId, out double latitude)
                && reader.TryGetNumericValue(lonField, docId, out double longitude))
            {
                minimumDistance = GeoEncodingUtils.HaversineDistance(
                    query.CentreLat, query.CentreLon, latitude, longitude);
            }

            if (minimumDistance <= query.RadiusMetres)
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
        }
    }

    private void ExecuteXYBoundingBoxQuery(XYBoundingBoxQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (!SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
                reader, query.Field, SpatialFieldKind.XYPoint, out _))
            return;

        XYRectangle bounds = query.Bounds;
        Span<byte> minimum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        Span<byte> maximum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        XYEncodingUtils.Encode(bounds.MinX, minimum);
        XYEncodingUtils.Encode(bounds.MinY, minimum[PackedBkdConfig.FixedBytesPerDimension..]);
        XYEncodingUtils.Encode(bounds.MaxX, maximum);
        XYEncodingUtils.Encode(bounds.MaxY, maximum[PackedBkdConfig.FixedBytesPerDimension..]);

        var matched = new RoaringBitmap();
        var documentIds = new List<int>();
        var visitor = new PackedBkdBoundsVisitor(minimum, maximum, matched, documentIds);
        if (!reader.IntersectPackedBkd(query.Field, ref visitor))
            return;

        CollectXYMatches(reader, query.Field, documentIds, query.Boost, ref collector);
    }

    private void ExecuteXYDistanceQuery(XYDistanceQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (!SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
                reader, query.Field, SpatialFieldKind.XYPoint, out _))
            return;

        double rawMinimumX = (double)query.Centre.X - query.Radius;
        double rawMinimumY = (double)query.Centre.Y - query.Radius;
        double rawMaximumX = (double)query.Centre.X + query.Radius;
        double rawMaximumY = (double)query.Centre.Y + query.Radius;
        var bounds = new XYRectangle(
            RoundMinimumCoordinate(rawMinimumX),
            RoundMinimumCoordinate(rawMinimumY),
            RoundMaximumCoordinate(rawMaximumX),
            RoundMaximumCoordinate(rawMaximumY));

        Span<byte> minimum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        Span<byte> maximum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        XYEncodingUtils.Encode(bounds.MinX, minimum);
        XYEncodingUtils.Encode(bounds.MinY, minimum[PackedBkdConfig.FixedBytesPerDimension..]);
        XYEncodingUtils.Encode(bounds.MaxX, maximum);
        XYEncodingUtils.Encode(bounds.MaxY, maximum[PackedBkdConfig.FixedBytesPerDimension..]);

        var matched = new RoaringBitmap();
        var documentIds = new List<int>();
        var visitor = new PackedBkdBoundsVisitor(minimum, maximum, matched, documentIds);
        if (!reader.IntersectPackedBkd(query.Field, ref visitor))
            return;

        double radiusSquared = (double)query.Radius * query.Radius;
        int docBase = reader.DocBase;
        float score = query.Boost;
        foreach (int docId in documentIds)
        {
            if (!reader.IsLive(docId)
                || !reader.TryGetBinaryDocValues(query.Field, docId, out var pointValues))
                continue;

            bool withinRadius = false;
            foreach (byte[] packedPoint in pointValues)
            {
                if (packedPoint.Length != 2 * PackedBkdConfig.FixedBytesPerDimension)
                    throw new InvalidDataException($"XY point DocValues for field '{query.Field}' are malformed.");

                double x = XYEncodingUtils.Decode(packedPoint);
                double y = XYEncodingUtils.Decode(packedPoint.AsSpan(PackedBkdConfig.FixedBytesPerDimension));
                double dx = x - query.Centre.X;
                double dy = y - query.Centre.Y;
                if (dx * dx + dy * dy <= radiusSquared)
                {
                    withinRadius = true;
                    break;
                }
            }

            if (withinRadius)
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
        }
    }

    private static void CollectXYMatches(
        SegmentReader reader,
        string field,
        List<int> documentIds,
        float boost,
        ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        foreach (int docId in documentIds)
        {
            if (reader.IsLive(docId))
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, field, boost));
        }
    }

    private static float RoundMinimumCoordinate(double value)
    {
        if (value <= -float.MaxValue)
            return -float.MaxValue;
        if (value >= float.MaxValue)
            return float.MaxValue;

        float rounded = (float)value;
        return rounded > value ? MathF.BitDecrement(rounded) : rounded;
    }

    private static float RoundMaximumCoordinate(double value)
    {
        if (value >= float.MaxValue)
            return float.MaxValue;
        if (value <= -float.MaxValue)
            return -float.MaxValue;

        float rounded = (float)value;
        return rounded < value ? MathF.BitIncrement(rounded) : rounded;
    }

    private static bool HasSingleValuedPackedGeoField(SegmentReader reader, string field)
        => SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
                reader, field, SpatialFieldKind.GeoPoint, out PackedBkdFieldMetadata metadata)
            && metadata.PointCount == metadata.DocumentCount
            && reader.HasBinaryDocValuesForEveryDocument(GeoPointDocValues.GetFieldName(field));

    private static void CollectPackedGeoBounds(
        SegmentReader reader,
        string field,
        GeoQueryBounds bounds,
        RoaringBitmap matched,
        List<int> documentIds)
    {
        Span<byte> minimum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        Span<byte> maximum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        for (int rangeIndex = 0; rangeIndex < bounds.LongitudeRangeCount; rangeIndex++)
        {
            GeoLongitudeRange longitude = bounds.GetLongitudeRange(rangeIndex);
            GeoEncodingUtils.WriteLonSortable(longitude.Minimum, minimum);
            GeoEncodingUtils.WriteLatSortable(bounds.MinimumLatitude, minimum[PackedBkdConfig.FixedBytesPerDimension..]);
            GeoEncodingUtils.WriteLonSortable(longitude.Maximum, maximum);
            GeoEncodingUtils.WriteLatSortable(bounds.MaximumLatitude, maximum[PackedBkdConfig.FixedBytesPerDimension..]);

            var visitor = new PackedBkdBoundsVisitor(minimum, maximum, matched, documentIds);
            reader.IntersectPackedBkd(field, ref visitor);
        }
    }

    private static void CollectLegacyGeoBounds(
        SegmentReader reader,
        string field,
        GeoQueryBounds bounds,
        RoaringBitmap matched,
        List<int> documentIds,
        bool packedFieldPresent)
    {
        string latField = field + "_lat";
        string lonField = field + "_lon";
        var latitudeCandidates = reader.GetNumericRange(latField, bounds.MinimumLatitude, bounds.MaximumLatitude);
        if (latitudeCandidates.Count == 0)
            return;

        string exactField = GeoPointDocValues.GetFieldName(field);
        foreach (var (docId, _) in latitudeCandidates)
        {
            if (!reader.IsLive(docId))
                continue;
            if (packedFieldPresent && reader.TryGetBinaryDocValues(exactField, docId, out _))
                continue;
            if (!reader.TryGetNumericValue(lonField, docId, out double longitude)
                || !bounds.ContainsLongitude(longitude)
                || matched.Contains(docId))
                continue;

            matched.Add(docId);
            documentIds.Add(docId);
        }
    }

    private static void CollectGeoMatches(
        SegmentReader reader,
        string field,
        GeoQueryBounds bounds,
        List<int> documentIds,
        float boost,
        bool useExactGeoDocValues,
        ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        string exactField = GeoPointDocValues.GetFieldName(field);
        // This pin (nested under the caller's segment query lease when there is one) keeps the
        // column and its mapped input valid for the loop.
        using var columnPin = reader.AcquireQueryLease();
        BinaryDocValuesColumn? exactColumn = null;
        if (useExactGeoDocValues)
            reader.TryGetPinnedBinaryDocValuesColumn(exactField, out exactColumn);
        foreach (int docId in documentIds)
        {
            if (!reader.IsLive(docId))
                continue;

            bool matches = false;
            int valueCount = 0;
            int firstValue = 0;
            if (exactColumn is not null)
                valueCount = exactColumn.GetValueRange(docId, out firstValue);
            if (valueCount > 0)
            {
                for (int valueIndex = firstValue; valueIndex < firstValue + valueCount; valueIndex++)
                {
                    DecodeGeoPoint(exactColumn!, valueIndex, field, out double latitude, out double longitude);
                    if (latitude >= bounds.MinimumLatitude && latitude <= bounds.MaximumLatitude
                        && bounds.ContainsLongitude(longitude))
                    {
                        matches = true;
                        break;
                    }
                }
            }
            else
            {
                matches = true;
            }

            if (matches)
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, field, boost));
        }
    }

    /// <summary>Decodes one exact geo point from a pinned binary column through a stack buffer.</summary>
    private static void DecodeGeoPoint(
        BinaryDocValuesColumn column,
        int valueIndex,
        string field,
        out double latitude,
        out double longitude)
    {
        Span<byte> buffer = stackalloc byte[GeoPointDocValues.ValueLength];
        int length = column.CopyValue(valueIndex, buffer);
        if (length != GeoPointDocValues.ValueLength
            || !GeoPointDocValues.TryDecode(buffer, out latitude, out longitude))
            throw new InvalidDataException($"Geo point DocValues for field '{field}' are malformed.");
    }

    private sealed class LiveDocsPostFilterMask : Util.IBitSet
    {
        private readonly SegmentReader _reader;
        private readonly Util.IBitSet? _queryFilter;

        public LiveDocsPostFilterMask(SegmentReader reader, Util.IBitSet? queryFilter)
        {
            _reader = reader;
            _queryFilter = queryFilter;
        }

        public int Cardinality => _queryFilter?.Cardinality ?? _reader.Info.LiveDocCount;

        public bool Contains(int docId)
            => _reader.IsLive(docId) && (_queryFilter?.Contains(docId) ?? true);
    }

    private static bool TryCreateGeoBounds(
        double minimumLatitude,
        double maximumLatitude,
        double minimumLongitude,
        double maximumLongitude,
        out GeoQueryBounds bounds)
    {
        bounds = default;
        if (!double.IsFinite(minimumLatitude) || !double.IsFinite(maximumLatitude)
            || !double.IsFinite(minimumLongitude) || !double.IsFinite(maximumLongitude)
            || minimumLatitude < -90 || maximumLatitude > 90 || minimumLatitude > maximumLatitude
            || minimumLongitude < -180 || minimumLongitude > 180
            || maximumLongitude < -180 || maximumLongitude > 180)
            return false;

        if (minimumLongitude <= maximumLongitude)
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(minimumLongitude, maximumLongitude), default, 1);
        }
        else
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(minimumLongitude, 180),
                new GeoLongitudeRange(-180, maximumLongitude), 2);
        }

        return true;
    }

    private static bool TryCreateGeoDistanceBounds(GeoDistanceQuery query, out GeoQueryBounds bounds)
    {
        bounds = default;
        if (!double.IsFinite(query.RadiusMetres) && !double.IsPositiveInfinity(query.RadiusMetres)
            || query.RadiusMetres < 0 || double.IsNaN(query.CentreLat) || double.IsNaN(query.CentreLon)
            || double.IsInfinity(query.CentreLat) || double.IsInfinity(query.CentreLon))
            return false;

        const double earthRadiusMetres = 6_371_000.0;
        double angularRadius = Math.Min(query.RadiusMetres / earthRadiusMetres, Math.PI);
        if (angularRadius >= Math.PI || query.CentreLat < -90 || query.CentreLat > 90
            || query.CentreLon < -180 || query.CentreLon > 180)
        {
            bounds = new GeoQueryBounds(-90, 90,
                new GeoLongitudeRange(-180, 180), default, 1);
            return true;
        }

        double centreLatitudeRadians = DegreesToRadians(query.CentreLat);
        double minimumLatitude = Math.Max(-90, query.CentreLat - RadiansToDegrees(angularRadius));
        double maximumLatitude = Math.Min(90, query.CentreLat + RadiansToDegrees(angularRadius));
        bool reachesPole = query.CentreLat + RadiansToDegrees(angularRadius) >= 90
            || query.CentreLat - RadiansToDegrees(angularRadius) <= -90;
        if (reachesPole)
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(-180, 180), default, 1);
            return true;
        }

        double longitudeRatio = Math.Sin(angularRadius) / Math.Cos(centreLatitudeRadians);
        double longitudeDelta = RadiansToDegrees(Math.Asin(Math.Clamp(longitudeRatio, -1, 1)));
        double west = query.CentreLon - longitudeDelta;
        double east = query.CentreLon + longitudeDelta;
        if (west < -180)
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(-180, east),
                new GeoLongitudeRange(west + 360, 180), 2);
        }
        else if (east > 180)
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(west, 180),
                new GeoLongitudeRange(-180, east - 360), 2);
        }
        else
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(west, east), default, 1);
        }

        return true;
    }

    private static double DegreesToRadians(double degrees) => degrees * (Math.PI / 180.0);
    private static double RadiansToDegrees(double radians) => radians * (180.0 / Math.PI);

    private readonly record struct GeoLongitudeRange(double Minimum, double Maximum);

    private readonly record struct GeoQueryBounds(
        double MinimumLatitude,
        double MaximumLatitude,
        GeoLongitudeRange FirstLongitudeRange,
        GeoLongitudeRange SecondLongitudeRange,
        int LongitudeRangeCount)
    {
        internal GeoLongitudeRange GetLongitudeRange(int index)
            => index switch
            {
                0 => FirstLongitudeRange,
                1 when LongitudeRangeCount > 1 => SecondLongitudeRange,
                _ => throw new ArgumentOutOfRangeException(nameof(index))
            };

        internal bool ContainsLongitude(double longitude)
        {
            for (int i = 0; i < LongitudeRangeCount; i++)
            {
                GeoLongitudeRange range = GetLongitudeRange(i);
                if (longitude >= range.Minimum && longitude <= range.Maximum)
                    return true;
            }

            return false;
        }
    }
}
