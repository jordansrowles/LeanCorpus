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
}
