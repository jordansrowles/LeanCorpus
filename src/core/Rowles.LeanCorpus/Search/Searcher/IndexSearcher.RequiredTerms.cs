using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    /// <summary>A term with at least this many times the documents of the rarest one is looked up for each candidate.</summary>
    private const int LookUpRatio = 16;

    /// <summary>
    /// Finds the documents that have every required term. The candidates come from the rarest term, a block at a time, and
    /// each other term removes those that it does not have. The rest are scored together, in the order of the clauses, so
    /// that a score does not depend on which term is the rarest in a segment. Optional terms add to the score, and enough
    /// of them must match.
    /// </summary>
    private static void ExecuteRequiredTerms<TRanges>(
        PostingsEnum[] required, TermScoring[] requiredScoring, int requiredCount,
        PostingsEnum[]? optional, TermScoring[]? optionalScoring, int optionalCount,
        PostingsEnum[]? mustNot, int mustNotCount,
        SegmentReader reader, ref TopNCollector collector, int minimumShouldMatch, TRanges ranges)
        where TRanges : struct, IRangeClauses
    {
        const int size = TermScoring.MaxDocuments;
        for (int i = 0; i < requiredCount; i++)
        {
            if (!required[i].MoveNextUnchecked(out _, out _))
                return;
        }

        int rarest = 0;
        for (int i = 1; i < requiredCount; i++)
        {
            if (required[i].DocFreq < required[rarest].DocFreq)
                rarest = i;
        }

        bool hasDeletions = reader.HasDeletions;
        // These postings are read a block at a time, so no run is longer than one. Each term has a row of frequencies.
        Span<int> frequencies = requiredCount <= 8 ? stackalloc int[requiredCount * size] : new int[requiredCount * size];
        Span<int> candidates = stackalloc int[size];
        bool more = true;
        do
        {
            required[rarest].GetRunUnchecked(out var docIds, out var leading, out int offset);
            docIds.CopyTo(candidates);
            var row = frequencies.Slice(rarest * size, size);
            for (int i = 0; i < docIds.Length; i++)
                row[i] = leading.IsEmpty ? 1 : leading[i] + offset;

            int count = docIds.Length;
            for (int i = 0; i < requiredCount && count > 0; i++)
            {
                if (i == rarest)
                    continue;
                bool looksUp = required[i].DocFreq / LookUpRatio >= required[rarest].DocFreq;
                count = looksUp
                    ? LookUp(ref required[i], candidates[..count], frequencies, i, ref more)
                    : Intersect(ref required[i], candidates[..count], frequencies, i, ref more);
            }

            // Removes the excluded documents. Those that stay keep their order.
            int kept = 0;
            for (int i = 0; i < count; i++)
            {
                int doc = candidates[i];
                if (hasDeletions && !reader.IsLive(doc) || IsExcluded(mustNot, mustNotCount, doc) || ranges.Exclude(doc))
                    continue;
                Keep(candidates, frequencies, i, kept++);
            }

            if (kept > 0)
            {
                CollectRequired(candidates[..kept], frequencies, requiredScoring, requiredCount,
                    optional, optionalScoring, optionalCount, reader.DocBase, ref collector, minimumShouldMatch, ranges);
            }
        }
        while (more && required[rarest].MoveToNextRunUnchecked());
    }

    /// <summary>
    /// Keeps the candidates that the term has too, by walking through both lists. Returns their number.
    /// </summary>
    private static int Intersect(ref PostingsEnum postings, Span<int> candidates, Span<int> frequencies, int term, ref bool more)
    {
        Span<int> places = stackalloc int[TermScoring.MaxDocuments + 1];
        Span<int> chosen = stackalloc int[TermScoring.MaxDocuments + 1];
        Span<int> matched = stackalloc int[TermScoring.MaxDocuments];
        var row = frequencies.Slice(term * TermScoring.MaxDocuments, TermScoring.MaxDocuments);
        int next = 0, kept = 0;
        while (true)
        {
            postings.GetRunUnchecked(out var docIds, out var found, out int offset);
            if (docIds[^1] < candidates[next])
            {
                if (!postings.AdvanceUnchecked(candidates[next], out _, out _))
                {
                    more = false;
                    break;
                }

                postings.GetRunUnchecked(out docIds, out found, out offset);
            }

            int shared = FindShared(candidates, docIds, chosen[kept..], places, ref next, out int place);
            for (int i = 0; i < shared; i++)
                matched[kept + i] = found.IsEmpty ? 1 : found[places[i]] + offset;
            kept += shared;
            postings.SkipInRunUnchecked(Math.Min(place, docIds.Length - 1));
            if (next == candidates.Length)
                break;
        }

        for (int i = 0; i < kept; i++)
        {
            int frequency = matched[i];
            Keep(candidates, frequencies, chosen[i], i);
            row[i] = frequency;
        }

        return kept;
    }

    /// <summary>
    /// Walks through two rising lists until one ends, and notes where both have the same number.
    /// </summary>
    /// <param name="first">The first list, read from <paramref name="next"/> on.</param>
    /// <param name="second">The second list, read from its start.</param>
    /// <param name="inFirst">Takes the places in the first list. It needs room for one more than can match.</param>
    /// <param name="inSecond">Takes the places in the second list, with the same room.</param>
    /// <param name="next">The place reached in the first list.</param>
    /// <param name="place">The place reached in the second list.</param>
    /// <returns>How many numbers both lists have.</returns>
    private static int FindShared(ReadOnlySpan<int> first, ReadOnlySpan<int> second, Span<int> inFirst, Span<int> inSecond,
        ref int next, out int place)
    {
        int i = next, j = 0, shared = 0;
        while (i < first.Length && j < second.Length)
        {
            int one = first[i], other = second[j];
            inFirst[shared] = i;
            inSecond[shared] = j;
            // Without a branch, because the processor cannot guess which list is behind.
            shared += one == other ? 1 : 0;
            i += one <= other ? 1 : 0;
            j += other <= one ? 1 : 0;
        }

        next = i;
        place = j;
        return shared;
    }

    /// <summary>Keeps the candidates that the term has too, by looking each up. Returns their number.</summary>
    private static int LookUp(ref PostingsEnum postings, Span<int> candidates, Span<int> frequencies, int term, ref bool more)
    {
        int kept = 0;
        for (int i = 0; i < candidates.Length; i++)
        {
            if (!postings.AdvanceUnchecked(candidates[i], out int doc, out int frequency))
            {
                more = false;
                break;
            }

            if (doc != candidates[i])
                continue;
            Keep(candidates, frequencies, i, kept);
            frequencies[term * TermScoring.MaxDocuments + kept++] = frequency;
        }

        return kept;
    }

    /// <summary>Moves a candidate and its frequencies to an earlier place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Keep(Span<int> candidates, Span<int> frequencies, int from, int to)
    {
        if (from == to)
            return;
        candidates[to] = candidates[from];
        for (int row = 0; row < frequencies.Length; row += TermScoring.MaxDocuments)
            frequencies[row + to] = frequencies[row + from];
    }

    /// <summary>Scores the documents that have every required term, and collects them in order.</summary>
    private static void CollectRequired<TRanges>(
        ReadOnlySpan<int> documents, ReadOnlySpan<int> frequencies, TermScoring[] requiredScoring, int requiredCount,
        PostingsEnum[]? optional, TermScoring[]? optionalScoring, int optionalCount,
        int docBase, ref TopNCollector collector, int minimumShouldMatch, TRanges ranges)
        where TRanges : struct, IRangeClauses
    {
        if (collector.OnlyCounts && minimumShouldMatch == 0)
        {
            collector.AddHits(documents.Length);
            return;
        }

        Span<float> scores = stackalloc float[TermScoring.MaxDocuments];
        Span<float> added = stackalloc float[TermScoring.MaxDocuments];
        scores.Clear();
        for (int i = 0; i < requiredCount; i++)
        {
            requiredScoring[i].Score(documents, frequencies.Slice(i * TermScoring.MaxDocuments, documents.Length), 0, added);
            for (int j = 0; j < documents.Length; j++)
                scores[j] += added[j];
        }

        for (int j = 0; j < documents.Length; j++)
        {
            int doc = documents[j];
            float score = scores[j];
            ranges.AddScore(doc, ref score);
            int matches = 0;
            for (int i = 0; i < optionalCount; i++)
            {
                if (!optional![i].AdvanceUnchecked(doc, out int found, out int frequency) || found != doc)
                    continue;
                matches++;
                optionalScoring![i].Score([doc], [frequency], 0, added);
                score += added[0];
            }

            if (matches >= minimumShouldMatch)
                collector.Collect(docBase + doc, score);
        }
    }
}
