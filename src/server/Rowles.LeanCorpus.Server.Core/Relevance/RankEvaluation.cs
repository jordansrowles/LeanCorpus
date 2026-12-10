using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Core.Relevance;

/// <summary>Computes ranking metrics for one rated query from its ordered hit identifiers.</summary>
internal static class RankEvaluation
{
    internal static RankEvaluationQueryResult Score(RatedQuery rated, IReadOnlyList<string> hits, RankEvaluationRequest request)
    {
        Dictionary<string, int> ratings = new(StringComparer.Ordinal);
        foreach (RatedDocument rating in rated.Ratings)
            ratings[rating.DocumentId] = Math.Max(rating.Rating, ratings.GetValueOrDefault(rating.DocumentId));
        int k = Math.Min(request.K, hits.Count);
        string[] unrated = hits.Take(k).Where(hit => !ratings.ContainsKey(hit)).ToArray();
        bool Relevant(string id) => ratings.TryGetValue(id, out int value) && value >= request.RelevantRatingThreshold;

        double score = request.Metric switch
        {
            RankMetric.PrecisionAtK => hits.Take(k).Count(Relevant) / (double)request.K,
            RankMetric.RecallAtK => Recall(hits.Take(k).Count(Relevant), ratings.Values.Count(value => value >= request.RelevantRatingThreshold)),
            RankMetric.MeanReciprocalRank => ReciprocalRank(hits, k, Relevant),
            RankMetric.NormalisedDiscountedCumulativeGain => Ndcg(hits, k, ratings, request.K),
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };
        return new RankEvaluationQueryResult(rated.Id, score, unrated);
    }

    private static double Recall(int found, int relevant) => relevant == 0 ? 0 : found / (double)relevant;

    private static double ReciprocalRank(IReadOnlyList<string> hits, int k, Func<string, bool> relevant)
    {
        for (int i = 0; i < k; i++)
        {
            if (relevant(hits[i]))
                return 1.0 / (i + 1);
        }
        return 0;
    }

    /// <summary>Uses the exponential gain <c>2^rating - 1</c> and a <c>log2(rank + 1)</c> discount.</summary>
    private static double Ndcg(IReadOnlyList<string> hits, int k, Dictionary<string, int> ratings, int depth)
    {
        double actual = 0;
        for (int i = 0; i < k; i++)
            actual += Gain(ratings.GetValueOrDefault(hits[i])) / Math.Log2(i + 2);
        int[] ideal = ratings.Values.Where(value => value > 0).OrderDescending().Take(depth).ToArray();
        double best = 0;
        for (int i = 0; i < ideal.Length; i++)
            best += Gain(ideal[i]) / Math.Log2(i + 2);
        return best == 0 ? 0 : actual / best;
    }

    private static double Gain(int rating) => Math.Pow(2, rating) - 1;
}
