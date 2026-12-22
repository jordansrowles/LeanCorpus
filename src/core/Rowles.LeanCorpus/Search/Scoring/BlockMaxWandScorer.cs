using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Codecs.Postings;

namespace Rowles.LeanCorpus.Search.Scoring;

/// <summary>
/// Block-Max WAND (Weak AND) scorer for top-K disjunctive query evaluation.
/// Uses per-block impact metadata (maxFreq, maxNorm) from skip entries
/// to skip postings blocks whose maximum possible score contribution
/// falls below the current threshold.
/// </summary>
internal sealed class BlockMaxWandScorer
{
    private readonly TermScorer[] _scorers;
    private int _blocksSkipped;
    private int _blocksScored;

    public int BlocksSkipped => _blocksSkipped;
    public int BlocksScored => _blocksScored;

    public BlockMaxWandScorer(TermScorer[] scorers)
    {
        _scorers = scorers;
    }

    /// <summary>
    /// Executes Block-Max WAND, collecting results into <paramref name="collector"/>.
    /// </summary>
    /// <param name="collector">The collector to receive scored documents.</param>
    /// <param name="isLive">Optional predicate that returns <see langword="true"/> for live documents. Deleted documents are skipped.</param>
    /// <param name="docBase">Global document-ID base for the segment being scored.</param>
    public void ScoreInto(ref TopNCollector collector, Func<int, bool>? isLive = null, int docBase = 0)
    {
        foreach (var scorer in _scorers)
            scorer.CurrentDoc = scorer.Postings.NextDoc();

        while (true)
        {
            int minDoc = BlockPostingsEnum.NoMoreDocs;
            foreach (var scorer in _scorers)
            {
                if (scorer.CurrentDoc < minDoc)
                    minDoc = scorer.CurrentDoc;
            }

            if (minDoc == BlockPostingsEnum.NoMoreDocs)
                break;

            float threshold = collector.MinScore;

            // Each term has its own blocks, so the limit holds only up to the first one that ends.
            float sumBlockMax = 0f;
            int limitEnd = BlockPostingsEnum.NoMoreDocs;
            foreach (var scorer in _scorers)
            {
                if (scorer.CurrentDoc == BlockPostingsEnum.NoMoreDocs)
                    continue;
                // A document may lack the term, so a negative score, as language models give, adds nothing.
                sumBlockMax += Math.Max(0f, scorer.GetCurrentBlockMaxScore(out int lastDocInBlock));
                limitEnd = Math.Min(limitEnd, lastDocInBlock);
            }

            if (sumBlockMax <= threshold && collector.TotalHits >= collector.Capacity)
            {
                _blocksSkipped++;
                if (limitEnd == BlockPostingsEnum.NoMoreDocs)
                    break;
                foreach (var scorer in _scorers)
                {
                    if (scorer.CurrentDoc <= limitEnd)
                        scorer.CurrentDoc = scorer.Postings.Advance(limitEnd + 1);
                }
                continue;
            }

            _blocksScored++;

            float totalScore = 0f;
            foreach (var scorer in _scorers)
            {
                if (scorer.CurrentDoc == minDoc)
                {
                    totalScore += scorer.ScoreCurrent();
                    scorer.CurrentDoc = scorer.Postings.NextDoc();
                }
            }

            if (isLive is null || isLive(minDoc))
                collector.Collect(docBase + minDoc, totalScore);
        }
    }

    public TopDocs Score(int topN)
    {
        var collector = new TopNCollector(topN);
        ScoreInto(ref collector);
        return collector.ToTopDocs();
    }

    /// <summary>
    /// A single term's postings list with precomputed per-block maximum scores.
    /// </summary>
    internal sealed class TermScorer
    {
        public BlockPostingsEnum Postings;
        public float[] BlockMaxScores;
        public float MaxScore;
        public int CurrentDoc;
        private int _currentBlock;
        private float _tailMaxScore;

        private readonly ScoreFunc _scoreFunc;
        private readonly ReadOnlyMemory<int>? _fieldLengths;
        private readonly float[]? _fieldBoosts;
        private readonly float _avgDl;

        /// <summary>Scoring delegate: (tf, docLength) → score.</summary>
        public delegate float ScoreFunc(int tf, int docLength);

        /// <summary>
        /// Creates a BM25-backed term scorer. Used by tests.
        /// </summary>
        public TermScorer(BlockPostingsEnum postings, float idf, float k1, float b, float avgDl,
            ReadOnlyMemory<int>? fieldLengths = null, float[]? fieldBoosts = null)
        {
            Postings = postings;
            _fieldLengths = fieldLengths;
            _fieldBoosts = fieldBoosts;
            _avgDl = avgDl;

            float k1p1 = k1 + 1f;
            float k1Scale = k1 * (1f - b);
            float k1BOverAvgDl = k1 * b / avgDl;

            _scoreFunc = (tf, dl) =>
                idf * ((tf * k1p1) / (tf + k1Scale + k1BOverAvgDl * dl));

            var skipEntries = postings.SkipEntries;
            BlockMaxScores = new float[skipEntries.Length];
            MaxScore = 0f;

            for (int i = 0; i < skipEntries.Length; i++)
            {
                ref readonly var skip = ref skipEntries[i];
                float score = _scoreFunc(MaxFrequency(skip), ShortestLength(skip));
                BlockMaxScores[i] = score;
                if (score > MaxScore) MaxScore = score;
            }

            CurrentDoc = BlockPostingsEnum.NoMoreDocs;
            UpdateMaxScoreWithTail();
        }

        /// <summary>
        /// Creates an LM-backed term scorer. The <paramref name="lmScore"/> delegate
        /// should call <c>similarity.ScoreLmPrecomputed(f1, f2, f3, tf, docLength)</c>.
        /// </summary>
        public TermScorer(BlockPostingsEnum postings,
            float f1, float f2, float f3,
            Func<float, float, float, float, int, float> lmScore,
            float avgDl,
            ReadOnlyMemory<int>? fieldLengths = null, float[]? fieldBoosts = null)
        {
            Postings = postings;
            _fieldLengths = fieldLengths;
            _fieldBoosts = fieldBoosts;
            _avgDl = avgDl;

            _scoreFunc = (tf, dl) => lmScore(f1, f2, f3, tf, dl);

            var skipEntries = postings.SkipEntries;
            BlockMaxScores = new float[skipEntries.Length];
            MaxScore = 0f;

            for (int i = 0; i < skipEntries.Length; i++)
            {
                ref readonly var skip = ref skipEntries[i];
                float score = _scoreFunc(MaxFrequency(skip), ShortestLength(skip));
                BlockMaxScores[i] = score;
                if (score > MaxScore) MaxScore = score;
            }

            CurrentDoc = BlockPostingsEnum.NoMoreDocs;
            UpdateMaxScoreWithTail();
        }

        // The norm byte is 1/(1+length) scaled to 255 and rounded, so the next byte up gives a length that is
        // never longer than the shortest document. Without a norm, assume the shortest length possible. The limit
        // is then safe for scoring models that score shorter documents higher, as BM25 and the built-in language
        // models do.
        private static int ShortestLength(in SkipEntry skip)
            => skip.MaxNormInBlock > 0 ? Math.Max(1, (int)(255f / (skip.MaxNormInBlock + 1) - 1f)) : 1;

        // The writer stores at most ushort.MaxValue, so that value can stand for any higher frequency.
        private static int MaxFrequency(in SkipEntry skip)
            => skip.MaxFreqInBlock == ushort.MaxValue ? int.MaxValue : skip.MaxFreqInBlock;

        /// <summary>
        /// Scans the tail block (docs not covered by skip entries) to ensure
        /// <see cref="MaxScore"/> is a safe upper bound for the entire postings list.
        /// </summary>
        private void UpdateMaxScoreWithTail()
        {
            int skipCount = BlockMaxScores.Length;
            int tailStartIndex = skipCount * PackedIntCodec.BlockSize;
            if (tailStartIndex >= Postings.DocFreqCount)
                return;

            int targetDocId = skipCount > 0
                ? Postings.SkipEntries[skipCount - 1].LastDocId + 1
                : 0;

            Postings.Advance(targetDocId);
            while (Postings.DocId != BlockPostingsEnum.NoMoreDocs)
            {
                float score = ScoreCurrent();
                if (score > _tailMaxScore)
                    _tailMaxScore = score;
                Postings.NextDoc();
            }
            MaxScore = Math.Max(MaxScore, _tailMaxScore);
            Postings.Reset();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float ScoreCurrent()
        {
            int tf = Postings.Freq;
            int docId = Postings.DocId;
            int dl = _fieldLengths is { } fieldLengths && (uint)docId < (uint)fieldLengths.Length
                ? fieldLengths.Span[docId]
                : (int)_avgDl;
            if (dl < 1) dl = 1;

            float score = _scoreFunc(tf, dl);

            if (_fieldBoosts is not null && (uint)docId < (uint)_fieldBoosts.Length)
            {
                float boost = _fieldBoosts[docId];
                if (Math.Abs(boost - 1.0f) > 1e-6f) score *= boost;
            }

            return score;
        }

        /// <summary>Returns the highest score in the block holding <see cref="CurrentDoc"/>, and that block's last document.</summary>
        public float GetCurrentBlockMaxScore(out int lastDocId)
        {
            var blocks = Postings.SkipEntries;
            while (_currentBlock < blocks.Length && blocks[_currentBlock].LastDocId < CurrentDoc)
                _currentBlock++;

            if (_currentBlock < blocks.Length)
            {
                lastDocId = blocks[_currentBlock].LastDocId;
                return BlockMaxScores[_currentBlock];
            }

            lastDocId = BlockPostingsEnum.NoMoreDocs;
            return _tailMaxScore;
        }
    }
}
