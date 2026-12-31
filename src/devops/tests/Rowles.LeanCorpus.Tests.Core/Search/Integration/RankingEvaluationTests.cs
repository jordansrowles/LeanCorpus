using Rowles.LeanCorpus.Search.Ranking;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class RankingEvaluationTests
{
    [Fact]
    public void Metrics_MatchHandCalculatedJudgementsAndReportUnjudged()
    {
        var metrics = RankingMetrics.Calculate(["a", "b", "c"], [
            new RelevanceJudgement("q", "a", 3),
            new RelevanceJudgement("q", "c", 1),
            new RelevanceJudgement("q", "d", 2)], 3);
        Assert.Equal(1d, metrics.PrecisionAtK, 6);
        Assert.Equal(2d / 3d, metrics.RecallAtK, 6);
        Assert.Equal(1d, metrics.ReciprocalRank, 6);
        Assert.Equal(2, metrics.JudgedResults);
        Assert.Equal(1, metrics.UnjudgedResults);
        Assert.Equal(3, metrics.RelevantDocuments);
        Assert.Equal((1d + 2d / 3d) / 3d, metrics.AveragePrecision, 10);
        Assert.Equal(7d + 1d / 2d, metrics.Dcg, 10);
        Assert.Equal(7.5 / (7d + 3d / Math.Log2(3) + 1d / 2d), metrics.Ndcg, 10);
    }

    [Fact]
    public void Metrics_CountUnjudgedResultsOnlyWhenAsked()
    {
        RelevanceJudgement[] judgements = [new("q", "b", 2), new("q", "c", 0), new("q", "e", 1)];
        string[] ranking = ["a", "b", "c", "d", "e"];

        var ignored = RankingMetrics.Calculate(ranking, judgements, 4);
        Assert.Equal(1d / 2d, ignored.PrecisionAtK, 10);
        Assert.Equal(1d / 2d, ignored.RecallAtK, 10);
        Assert.Equal(1d / 2d, ignored.ReciprocalRank, 10);
        Assert.Equal((1d / 2d) / 2d, ignored.AveragePrecision, 10);
        Assert.Equal(3d / Math.Log2(3), ignored.Dcg, 10);
        Assert.Equal((3d / Math.Log2(3)) / (3d + 1d / Math.Log2(3)), ignored.Ndcg, 10);

        var counted = RankingMetrics.Calculate(ranking, judgements, 4, UnjudgedDocumentPolicy.TreatAsNonRelevant);
        Assert.Equal(1d / 4d, counted.PrecisionAtK, 10);
        Assert.Equal(ignored with { PrecisionAtK = counted.PrecisionAtK }, counted);
    }

    [Fact(DisplayName = "Ranking metrics: A document that is ranked twice counts as relevant once")]
    public void Metrics_CountARepeatedDocumentOnce()
    {
        RelevanceJudgement[] judgements = [new("q", "a", 1), new("q", "b", 1)];

        var metrics = RankingMetrics.Calculate(["a", "a", "a", "b"], judgements, 4);
        Assert.Equal(2d / 4d, metrics.PrecisionAtK, 10);
        Assert.Equal(1d, metrics.RecallAtK, 10);
        Assert.Equal((1d + 2d / 4d) / 2d, metrics.AveragePrecision, 10);
        Assert.Equal(1d + 1d / Math.Log2(5), metrics.Dcg, 10);
        Assert.InRange(metrics.Ndcg, 0d, 1d);
        Assert.Equal(4, metrics.JudgedResults);
    }

    [Fact]
    public void Mmr_ZeroNoveltyPreservesRelevanceOrder()
    {
        var selected = MaximumMarginalRelevance.Select([
            new ScoreDoc(1, 3), new ScoreDoc(2, 2), new ScoreDoc(3, 4)], 3, 1,
            static (_, _) => 1);
        Assert.Equal([3, 1, 2], selected.Select(static s => s.Document.DocId));
    }

    [Fact]
    public void Mmr_DiversifiesSimilarCandidate()
    {
        var selected = MaximumMarginalRelevance.Select([
            new ScoreDoc(10, 10), new ScoreDoc(11, 9), new ScoreDoc(12, 8)], 2, .25f,
            static (left, right) => left == 11 || right == 11 ? .99f : 0f);
        Assert.Equal([10, 12], selected.Select(static s => s.Document.DocId));
        Assert.Equal(0f, selected[0].MaximumSimilarity);
        Assert.Equal(0f, selected[1].MaximumSimilarity);
    }

    [Fact(DisplayName = "MMR: Of two equal values, the lower document number comes first")]
    public void Mmr_EqualValuesGoByDocument()
    {
        // After document 9, document 5 has 0.5 * 2 - 0.5 * 1 and document 1 has 0.5 * 1.
        var selected = MaximumMarginalRelevance.Select([
            new ScoreDoc(9, 4), new ScoreDoc(5, 2), new ScoreDoc(1, 1)], 2, .5f,
            static (left, right) => left == 5 || right == 5 ? 1f : 0f);
        Assert.Equal([9, 1], selected.Select(static s => s.Document.DocId));
        Assert.Equal(.5f, selected[1].SelectionValue);
    }

    [Fact(DisplayName = "MMR: A score of negative infinity ranks last, and a score that is not a number is left out")]
    public void Mmr_ScoresThatAreNotFinite()
    {
        var selected = MaximumMarginalRelevance.Select([
            new ScoreDoc(1, float.NegativeInfinity), new ScoreDoc(2, float.NaN), new ScoreDoc(3, 1), new ScoreDoc(0, float.NegativeInfinity)], 4, .5f,
            static (_, _) => 0f);
        Assert.Equal([3, 0, 1], selected.Select(static s => s.Document.DocId));
        Assert.Equal([1, 2, 3], selected.Select(static s => s.Position));
    }

    [Fact]
    public void Mmr_MissingSimilarityCanExcludeCandidates()
    {
        var selected = MaximumMarginalRelevance.Select([
            new ScoreDoc(1, 2), new ScoreDoc(2, 1)], 2, .5f,
            static (_, _) => null, MissingSimilarityPolicy.ExcludeCandidate);
        Assert.Single(selected);
        Assert.Equal(1, selected[0].Document.DocId);
    }
}
