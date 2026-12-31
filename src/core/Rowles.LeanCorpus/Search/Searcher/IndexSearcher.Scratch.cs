using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    [ThreadStatic] private static SearchScratch? t_scratch;

    /// <summary>The arrays that searches on this thread reuse.</summary>
    private static SearchScratch Scratch => t_scratch ??= new SearchScratch();

    /// <summary>
    /// Arrays kept from one search to the next, so that a search allocates little. One search uses them at a time:
    /// a scorer that searches again gets others through <see cref="ScoreWithOwnScratch"/>.
    /// </summary>
    private sealed class SearchScratch
    {
        public PostingsEnum[]? Postings;
        public ScoreDoc[]? CollectorHeap;
        public HashSet<(string Field, string Term)>? DocFreqTerms;

        public float[]? PatternScores;
        public bool[]? PatternSeen;
        public int[]? PatternDocIds;
        public int[]? PatternCounts;
        public float[]? PatternScratchScores;
        public int[]? PatternScratchDocIds;

        public float[]? FallbackScores;
        public bool[]? FallbackInCandidate;
        public int[]? FallbackCandidateIds;
        public bool[]? FallbackInClause;
        public int[]? FallbackShouldMatches;
        public bool FallbackInUse;
        public OrWindow? OrWindow;

        /// <summary>The arrays of searches made by a scorer during this one.</summary>
        public SearchScratch? Nested;
    }

    /// <summary>Calls a caller's scorer, which may search on this thread while the outer search uses its arrays.</summary>
    private static float ScoreWithOwnScratch(Scorer scorer, int docId, float score)
    {
        SearchScratch? outer = t_scratch;
        t_scratch = outer?.Nested;
        try
        {
            return scorer.Score(docId, score);
        }
        finally
        {
            if (outer is not null)
                outer.Nested = t_scratch;
            t_scratch = outer;
        }
    }

    /// <summary>
    /// Tells a search over many segments when to end. A cancelled token throws, while a deadline or the token of
    /// <see cref="SearchOptions"/> ends the search with the results found so far.
    /// </summary>
    internal sealed class SearchStop
    {
        private readonly SearchOptions? _options;
        private readonly System.Diagnostics.Stopwatch? _stopwatch;
        private readonly long? _deadlineTicks;
        private volatile bool _stopped;

        internal SearchStop(CancellationToken cancellationToken) => Cancellation = cancellationToken;

        internal SearchStop(SearchOptions options, System.Diagnostics.Stopwatch stopwatch, long? deadlineTicks)
        {
            _options = options;
            _stopwatch = stopwatch;
            _deadlineTicks = deadlineTicks;
        }

        /// <summary>The token that throws.</summary>
        internal CancellationToken Cancellation { get; }

        /// <summary>Whether an earlier check ended the search, so that its results are partial.</summary>
        internal bool IsStopped => _stopped;

        /// <summary>Called between segments. Returns whether the search has to end here.</summary>
        internal bool Check()
        {
            Cancellation.ThrowIfCancellationRequested();
            // Only ever set, so a thread that checked just before the end cannot undo what another has seen since.
            if (!_stopped && _options is not null
                && (_options.CancellationToken.IsCancellationRequested
                    || (_deadlineTicks.HasValue && _stopwatch!.ElapsedTicks > _deadlineTicks.Value)))
            {
                _stopped = true;
            }

            return _stopped;
        }

        /// <summary>Marks the results of a search that was ended.</summary>
        internal TopDocs Mark(TopDocs results) => _stopped ? results.AsPartial() : results;
    }
}
