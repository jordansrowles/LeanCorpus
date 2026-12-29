using System.Runtime.CompilerServices;
namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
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
