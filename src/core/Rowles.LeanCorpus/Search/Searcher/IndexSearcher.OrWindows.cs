using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    /// <summary>The scores of <see cref="Size"/> documents in a row, added up one clause at a time.</summary>
    private sealed class OrWindow
    {
        internal const int Size = 4_096;

        public readonly float[] Scores = new float[Size];
        public readonly ulong[] Matches = new ulong[Size / 64];
        public readonly int[] Counts = new int[Size];

        /// <summary>Takes the window of this thread, so that a search made during this one gets another. It is empty.</summary>
        internal static OrWindow Take()
        {
            var scratch = Scratch;
            var window = scratch.OrWindow ?? new OrWindow();
            scratch.OrWindow = null;
            return window;
        }

        /// <summary>Gives back a window that is empty again. After an exception it is left to the garbage collector.</summary>
        internal void Return() => Scratch.OrWindow = this;
    }

    /// <summary>
    /// Finds and scores the documents with any of the terms. Each term adds its scores to a window of documents directly
    /// from its decoded blocks, which is much faster than looking for the next document of all terms again and again. The
    /// clauses add in the same order for every document, so that a score does not depend on the window.
    /// </summary>
    private static void ExecuteShouldOnlyWindows<TRanges>(
        PostingsEnum[] postings, TermScoring[] clauses, int clauseCount, PostingsEnum[]? mustNot, int mustNotCount,
        SegmentReader reader, ref TopNCollector collector, int minimumShouldMatch, TRanges ranges)
        where TRanges : struct, IRangeClauses
    {
        Span<int> next = clauseCount <= 256 ? stackalloc int[clauseCount] : new int[clauseCount];
        for (int i = 0; i < clauseCount; i++)
            next[i] = postings[i].MoveNextUnchecked(out int doc, out _) ? doc : int.MaxValue;

        var window = OrWindow.Take();
        bool checksCounts = minimumShouldMatch > 1;
        bool scores = !collector.OnlyCounts;
        bool takesAll = !checksCounts && mustNotCount == 0 && !ranges.Any && !reader.HasDeletions && collector.TakesOnlyCandidates;
        while (true)
        {
            int start = int.MaxValue;
            foreach (int doc in next)
                start = Math.Min(start, doc);
            if (start == int.MaxValue)
                break;

            int last = 0;
            for (int i = 0; i < clauseCount; i++)
            {
                if ((uint)(next[i] - start) < OrWindow.Size)
                    next[i] = AddClause(ref postings[i], in clauses[i], window, start, scores, checksCounts, ref last);
            }

            var matches = window.Matches.AsSpan(0, (last >> 6) + 1);
            if (takesAll)
            {
                int hits = 0;
                foreach (ulong word in matches)
                    hits += BitOperations.PopCount(word);
                collector.AddHits(hits);
                if (scores)
                    CollectCandidates(window, matches, hits, start + reader.DocBase, ref collector);
                matches.Clear();
            }
            else
            {
                CollectWindow(window, matches, start, mustNot, mustNotCount, reader, ref collector, minimumShouldMatch, ranges);
            }
        }

        window.Return();
    }

    /// <summary>Adds the documents of one term to the window. Returns the first document after it.</summary>
    private static int AddClause(ref PostingsEnum postings, in TermScoring clause, OrWindow window, int start,
        bool scores, bool counts, ref int last)
    {
        ref ulong matches = ref window.Matches[0];
        Span<float> added = stackalloc float[TermScoring.MaxDocuments];
        do
        {
            postings.GetRunUnchecked(out var docIds, out var frequencies, out int frequencyOffset);
            // The documents rise, so the ones in the window come first.
            int count = (uint)(docIds[^1] - start) < OrWindow.Size ? docIds.Length : CountInWindow(docIds, start);
            var inside = docIds[..count];
            foreach (int doc in inside)
            {
                int slot = doc - start & OrWindow.Size - 1;
                Unsafe.Add(ref matches, slot >> 6) |= 1UL << slot;
            }

            if (counts)
            {
                foreach (int doc in inside)
                    window.Counts[doc - start & OrWindow.Size - 1]++;
            }

            for (int first = 0; scores && first < count; first += TermScoring.MaxDocuments)
            {
                int size = Math.Min(count - first, TermScoring.MaxDocuments);
                var some = inside.Slice(first, size);
                clause.Score(some, frequencies.IsEmpty ? default : frequencies.Slice(first, size), frequencyOffset, added);
                for (int i = 0; i < some.Length; i++)
                    window.Scores[some[i] - start] += added[i];
            }

            if (count > 0)
                last = Math.Max(last, inside[^1] - start);
            if (count < docIds.Length)
            {
                postings.SkipInRunUnchecked(count);
                return docIds[count];
            }
        }
        while (postings.MoveToNextRunUnchecked());

        return int.MaxValue;
    }

    private static int CountInWindow(ReadOnlySpan<int> docIds, int start)
    {
        int low = 0, high = docIds.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if ((uint)(docIds[middle] - start) < OrWindow.Size)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    /// <summary>Collects the documents that can be among the first results. Every hit is counted already.</summary>
    private static void CollectCandidates(OrWindow window, ReadOnlySpan<ulong> matches, int hits, int start, ref TopNCollector collector)
    {
        var scores = window.Scores.AsSpan(0, matches.Length * 64);
        // Looking at every score costs less than following the bits when many of them match.
        if (Vector128.IsHardwareAccelerated && collector.IsFull && collector.MinScore > 0f && hits > scores.Length / 16)
        {
            for (int slot = 0; slot < scores.Length; slot += 8)
            {
                var least = Vector128.Create(collector.MinScore);
                var reached = Vector128.GreaterThanOrEqual(Vector128.Create(scores.Slice(slot, 4)), least)
                    | Vector128.GreaterThanOrEqual(Vector128.Create(scores.Slice(slot + 4, 4)), least);
                if (reached == Vector128<float>.Zero)
                    continue;
                for (int i = slot; i < slot + 8; i++)
                {
                    if (scores[i] >= collector.MinScore)
                        collector.CollectCandidate(start + i, scores[i]);
                }
            }

            scores.Clear();
            return;
        }

        for (int index = 0; index < matches.Length; index++)
        {
            for (ulong word = matches[index]; word != 0; word &= word - 1)
            {
                int slot = (index << 6) + BitOperations.TrailingZeroCount(word);
                collector.CollectCandidate(start + slot, scores[slot]);
                scores[slot] = 0f;
            }
        }
    }

    /// <summary>Collects the documents of a window in order, and leaves it empty.</summary>
    private static void CollectWindow<TRanges>(OrWindow window, Span<ulong> matches, int start,
        PostingsEnum[]? mustNot, int mustNotCount, SegmentReader reader, ref TopNCollector collector,
        int minimumShouldMatch, TRanges ranges)
        where TRanges : struct, IRangeClauses
    {
        bool hasDeletions = reader.HasDeletions;
        int docBase = reader.DocBase;
        for (int index = 0; index < matches.Length; index++)
        {
            ulong word = matches[index];
            matches[index] = 0;
            for (; word != 0; word &= word - 1)
            {
                int slot = (index << 6) + BitOperations.TrailingZeroCount(word);
                int doc = start + slot;
                float score = window.Scores[slot];
                window.Scores[slot] = 0f;
                if (minimumShouldMatch > 1)
                {
                    int count = window.Counts[slot];
                    window.Counts[slot] = 0;
                    if (count < minimumShouldMatch)
                        continue;
                }

                if (hasDeletions && !reader.IsLive(doc) || IsExcluded(mustNot, mustNotCount, doc) || ranges.Exclude(doc))
                    continue;
                ranges.AddScore(doc, ref score);
                collector.Collect(docBase + doc, score);
            }
        }
    }

    private static bool IsExcluded(PostingsEnum[]? mustNot, int count, int doc)
    {
        for (int i = 0; i < count; i++)
        {
            if (mustNot![i].AdvanceUnchecked(doc, out int found, out _) && found == doc)
                return true;
        }

        return false;
    }
}
