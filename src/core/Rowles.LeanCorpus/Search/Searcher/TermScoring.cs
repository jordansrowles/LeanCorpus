using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>What one term adds to the score of a document, for many documents at once.</summary>
internal readonly struct TermScoring(
    ISimilarity similarity, (float First, float Second, float Third) factors, float boost,
    ReadOnlyMemory<int>? fieldLengths, float[]? fieldBoosts)
{
    /// <summary>The most documents to score at once: a block of postings.</summary>
    internal const int MaxDocuments = 128;

    private readonly bool _isBm25 = similarity is Bm25Similarity;
    private readonly ReadOnlyMemory<int> _fieldLengths = fieldLengths ?? default;

    /// <summary>
    /// Scores documents in rising order. The result is the same to the last bit as when each is scored alone.
    /// </summary>
    /// <param name="docIds">At most <see cref="MaxDocuments"/> documents of the segment.</param>
    /// <param name="frequencies">Their frequencies, or empty if every one is 1.</param>
    /// <param name="frequencyOffset">What to add to each frequency.</param>
    /// <param name="scores">Takes a score for each document.</param>
    internal void Score(ReadOnlySpan<int> docIds, ReadOnlySpan<int> frequencies, int frequencyOffset, Span<float> scores)
    {
        var lengths = _fieldLengths.Span;
        scores = scores[..docIds.Length];
        int i = 0;
        // The documents rise, so the last one tells whether all have a length.
        if (_isBm25 && fieldBoosts is null && Vector128.IsHardwareAccelerated && !frequencies.IsEmpty
            && docIds.Length >= Vector128<int>.Count && (uint)docIds[^1] < (uint)lengths.Length)
        {
            var offset = Vector128.Create(frequencyOffset);
            for (; i <= docIds.Length - Vector128<int>.Count; i += Vector128<int>.Count)
            {
                var four = Vector128.Create(boost) * Bm25Scorer.ScorePrecomputed(factors.First, factors.Second,
                    Vector128.Create(frequencies.Slice(i, 4)) + offset,
                    Vector128.Create(lengths[docIds[i]], lengths[docIds[i + 1]], lengths[docIds[i + 2]], lengths[docIds[i + 3]]));
                four.CopyTo(scores.Slice(i, 4));
            }
        }

        for (; i < docIds.Length; i++)
        {
            int doc = docIds[i];
            int length = (uint)doc < (uint)lengths.Length ? lengths[doc] : 1;
            scores[i] = ScoreOne(doc, frequencies.IsEmpty ? 1 : frequencies[i] + frequencyOffset, length);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float ScoreOne(int doc, int frequency, int length)
    {
        float score = _isBm25
            ? Bm25Scorer.ScorePrecomputed(factors.First, factors.Second, frequency, length)
            : similarity.ScoreLmPrecomputed(factors.First, factors.Second, factors.Third, frequency, length);
        if (fieldBoosts is not null && (uint)doc < (uint)fieldBoosts.Length)
            score *= fieldBoosts[doc];
        return boost * score;
    }
}
