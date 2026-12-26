using System.Runtime.InteropServices;
using Rowles.LeanCorpus.Codecs.DocValues;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private static bool IsNumberRange(Query query) => query is RangeQuery or Int64RangeQuery;

    /// <summary>
    /// Prepares a number range that is answered by looking up the number of each document that the other clauses find.
    /// </summary>
    /// <returns>
    /// The lookup, or <see langword="null"/> when this segment's column cannot answer for the indexed points. The range
    /// must then be searched.
    /// </returns>
    private static RangeLookup? TryCreateRangeLookup(Query query, SegmentReader reader)
    {
        NumericDocValuesColumn? doubles = null;
        Int64DocValuesColumn? integers = null;
        bool usable = query switch
        {
            RangeQuery range => reader.TryGetNumericRangeColumn(range.Field, out doubles),
            Int64RangeQuery range => reader.TryGetInt64RangeColumn(range.Field, out integers),
            _ => false
        };
        if (!usable)
            return null;

        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        return new RangeLookup(query, reader, doubles, integers, fieldBoosts);
    }

    /// <summary>Whether documents match a number range, read from the segment's packed column.</summary>
    /// <remarks>For use only while the caller holds the segment's query lease, which keeps the column's file open.</remarks>
    private sealed class RangeLookup(
        Query query, SegmentReader reader, NumericDocValuesColumn? doubles, Int64DocValuesColumn? integers, float[]? fieldBoosts)
    {
        private readonly RangeQuery? _doubleRange = query as RangeQuery;
        private readonly Int64RangeQuery? _integerRange = query as Int64RangeQuery;

        /// <summary>Gets the most documents that the range can have, known only roughly.</summary>
        internal long EstimatedCount { get; } = query switch
        {
            RangeQuery range => reader.EstimateNumericRange(range.Field, range.Min, range.Max),
            Int64RangeQuery range => reader.EstimateInt64Range(range.Field, range.Min, range.Max),
            _ => long.MaxValue
        };

        /// <summary>
        /// Whether looking up each candidate costs less than searching the range. A document that a search finds costs
        /// about twice as much as one that is looked up.
        /// </summary>
        internal bool IsQuickerThanSearch(int candidateCount) => candidateCount <= EstimatedCount * 2;

        internal bool Contains(int docId)
        {
            if (_doubleRange is { } doubleRange)
            {
                return doubles!.TryGetValueUnderLease(docId, out double number)
                    && IsWithinRange(number, doubleRange.Min, doubleRange.Max, doubleRange.IncludeMin, doubleRange.IncludeMax);
            }

            Int64RangeQuery integerRange = _integerRange!;
            return integers!.TryGetValueUnderLease(docId, out long integer)
                && IsWithinRange(integer, integerRange.Min, integerRange.Max, integerRange.IncludeMin, integerRange.IncludeMax);
        }

        internal float Score(int docId) => ApplyFieldBoost(fieldBoosts, docId, query.Boost);
    }

    /// <summary>
    /// The number ranges of a Boolean query whose other clauses are all terms. A type parameter rather than a nullable
    /// argument, so that queries without a range run the same compiled loop as before.
    /// </summary>
    private interface IRangeClauses
    {
        bool Any { get; }

        /// <summary>Whether a required range misses the document or a prohibited one contains it.</summary>
        bool Exclude(int docId);

        void AddScore(int docId, ref float score);
    }

    private readonly struct NoRangeClauses : IRangeClauses
    {
        public bool Any => false;
        public bool Exclude(int docId) => false;
        public void AddScore(int docId, ref float score) { }
    }

    private readonly struct RangeClauses(RangeLookup[] required, RangeLookup[] prohibited) : IRangeClauses
    {
        public bool Any => true;

        public bool Exclude(int docId)
        {
            foreach (var range in required)
            {
                if (!range.Contains(docId))
                    return true;
            }
            foreach (var range in prohibited)
            {
                if (range.Contains(docId))
                    return true;
            }
            return false;
        }

        public void AddScore(int docId, ref float score)
        {
            foreach (var range in required)
                score += range.Score(docId);
        }
    }

    private static bool TryCreateRangeClauses(
        IReadOnlyList<BooleanClause> clauses, SegmentReader reader, int requiredCount, int prohibitedCount, out RangeClauses ranges)
    {
        ranges = default;
        var required = requiredCount == 0 ? [] : new RangeLookup[requiredCount];
        var prohibited = prohibitedCount == 0 ? [] : new RangeLookup[prohibitedCount];
        int nextRequired = 0, nextProhibited = 0;
        foreach (var clause in clauses)
        {
            if (!IsNumberRange(clause.Query))
                continue;
            if (TryCreateRangeLookup(clause.Query, reader) is not { } lookup)
                return false;
            if (clause.Occur == Occur.Must)
                required[nextRequired++] = lookup;
            else
                prohibited[nextProhibited++] = lookup;
        }

        ranges = new RangeClauses(required, prohibited);
        return true;
    }

    /// <summary>
    /// Runs a Boolean query of terms that is required together with number ranges, such as several optional words and a
    /// date range, without collecting the terms' documents first.
    /// </summary>
    private bool TryExecuteTermsInRanges(IReadOnlyList<BooleanClause> clauses, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector, int requiredRanges, int prohibitedRanges)
    {
        BooleanQuery? terms = null;
        foreach (var clause in clauses)
        {
            if (!IsNumberRange(clause.Query))
                terms = clause.Query as BooleanQuery;
        }

        // A boost would apply to the terms' scores and not to the ranges'.
        if (terms is null || !terms.Boost.Equals(1f) || requiredRanges + prohibitedRanges == 0) // NOSONAR: S1244, any boost but the default counts.
            return false;

        int must = 0, should = 0, mustNot = 0;
        foreach (var clause in terms.Clauses)
        {
            if (clause.Query is not TermQuery)
                return false;
            switch (clause.Occur)
            {
                case Occur.Must: must++; break;
                case Occur.Should: should++; break;
                case Occur.MustNot: mustNot++; break;
            }
        }

        if (must == 0 && should > MaxScannedShouldClauses
            || !TryCreateRangeClauses(clauses, reader, requiredRanges, prohibitedRanges, out var ranges))
            return false;

        ExecuteBooleanStreaming(terms.Clauses, reader, globalDFs, ref collector,
            must, should, mustNot, terms.MinimumNumberShouldMatch, ranges);
        return true;
    }

    /// <summary>
    /// Prepares the ranges of a general Boolean query that can be looked up, by clause index, or returns
    /// <see langword="null"/> when there are none. At least one clause is left to find the candidates.
    /// </summary>
    private static RangeLookup?[]? CreateRangeLookups(IReadOnlyList<BooleanClause> clauses, SegmentReader reader, bool hasMust)
    {
        RangeLookup?[]? lookups = null;
        int smallest = -1;
        bool hasCandidates = !hasMust;
        for (int i = 0; i < clauses.Count; i++)
        {
            var clause = clauses[i];
            bool required = clause.Occur == Occur.Must;
            // Without a required clause, the optional ones find the candidates.
            if (clause.Occur == Occur.Should && !hasMust || !IsNumberRange(clause.Query)
                || TryCreateRangeLookup(clause.Query, reader) is not { } lookup)
            {
                hasCandidates |= required;
                continue;
            }

            lookups ??= new RangeLookup?[clauses.Count];
            lookups[i] = lookup;
            if (required && (smallest < 0 || lookup.EstimatedCount < lookups[smallest]!.EstimatedCount))
                smallest = i;
        }

        // With nothing else required, the smallest range is searched to find the candidates for the others.
        if (!hasCandidates)
            lookups![smallest] = null;
        return lookups;
    }

    /// <summary>Keeps the candidates that every required range contains, adds the ranges' scores and returns how many are left.</summary>
    private int KeepDocumentsInRanges(
        IReadOnlyList<BooleanClause> clauses, RangeLookup?[] lookups, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, Span<int> candidateIds, bool[] inCandidate, float[] scores)
    {
        for (int i = 0; i < lookups.Length; i++)
        {
            if (clauses[i].Occur != Occur.Must || lookups[i] is not { } range)
                continue;

            int kept = 0;
            if (!range.IsQuickerThanSearch(candidateIds.Length))
            {
                // Each document is found once: a range over repeated numbers has no lookup.
                var found = CollectionsMarshal.AsSpan(ExecuteSubQuery(clauses[i].Query, reader, globalDFs));
                foreach (var match in found)
                {
                    if (inCandidate[match.DocId])
                    {
                        scores[match.DocId] += match.Score;
                        found[kept++] = match;
                    }
                }
                foreach (int docId in candidateIds)
                    inCandidate[docId] = false;
                for (int k = 0; k < kept; k++)
                {
                    candidateIds[k] = found[k].DocId;
                    inCandidate[found[k].DocId] = true;
                }
                candidateIds = candidateIds[..kept];
                continue;
            }

            foreach (int docId in candidateIds)
            {
                if (range.Contains(docId))
                {
                    scores[docId] += range.Score(docId);
                    candidateIds[kept++] = docId;
                }
                else
                {
                    inCandidate[docId] = false;
                }
            }
            candidateIds = candidateIds[..kept];
        }
        return candidateIds.Length;
    }
}
