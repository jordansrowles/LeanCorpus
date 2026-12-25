using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class RelevanceTests
{
    #region Rescore

    [Fact]
    public async Task RescoreReranksTheWindowAndRefusesUnorderedSearches()
    {
        await using IndexScope scope = await OpenAsync();
        SearchRequest request = new(new MatchAllQueryDefinition(), Size: 2, Rescore: new RescoreDefinition(new TermQueryDefinition("brand", "peak"), WindowSize: 10, RescoreQueryWeight: 10));

        SearchResponse rescored = await scope.SearchAsync(request);
        Assert.Equal(["b", "c"], rescored.Hits.Select(hit => hit.DocumentId).Order(StringComparer.Ordinal));
        Assert.Equal(4, rescored.TotalHits);
        Assert.Null(rescored.NextSearchAfter);

        Assert.Equal("invalid_search_request", (await scope.Server.SearchAsync(IndexScope.IndexName, request with { Rescore = request.Rescore! with { WindowSize = 1 } })).Failure?.Code);
        Assert.Equal("invalid_search_request", (await scope.Server.SearchAsync(IndexScope.IndexName, request with { Rescore = request.Rescore! with { WindowSize = 1_001 } })).Failure?.Code);
        Assert.Equal("unsupported_search", (await scope.Server.SearchAsync(IndexScope.IndexName, request with { Sort = [new SortDefinition("brand", SortDirection.Ascending)] })).Failure?.Code);
    }

    #endregion

    #region Suggest

    [Fact]
    public async Task TermSuggestionsCorrectEachAnalysedToken()
    {
        await using IndexScope scope = await OpenAsync();

        SuggestResponse keyword = (await scope.Server.SuggestAsync(IndexScope.IndexName, new SuggestRequest("swiff", "brand"))).Value!;
        SuggestOption corrected = Assert.Single(Assert.Single(keyword.Entries).Options);
        Assert.Equal(("swift", 2L), (corrected.Text, corrected.DocumentFrequency));
        Assert.Equal(1, corrected.EditDistance);

        SuggestResponse text = (await scope.Server.SuggestAsync(IndexScope.IndexName, new SuggestRequest("Runnign Shoos", "title"))).Value!;
        Assert.Equal(["runnign", "shoos"], text.Entries.Select(entry => entry.Token));
        Assert.Equal("running", text.Entries[0].Options[0].Text);
        Assert.Equal("shoes", text.Entries[1].Options[0].Text);
    }

    [Fact]
    public async Task CompletionSuggestsIndexedTermsWithThePrefixAndRefusesBadRequests()
    {
        await using IndexScope scope = await OpenAsync();

        SuggestResponse completed = (await scope.Server.SuggestAsync(IndexScope.IndexName, new SuggestRequest("trail ru", "title", SuggestMode.Completion))).Value!;
        SuggestOption option = Assert.Single(Assert.Single(completed.Entries).Options);
        Assert.Equal(("running", 2L), (option.Text, option.DocumentFrequency));

        Assert.Equal("invalid_suggest_request", (await scope.Server.SuggestAsync(IndexScope.IndexName, new SuggestRequest("x", "price"))).Failure?.Code);
        Assert.Equal("invalid_suggest_request", (await scope.Server.SuggestAsync(IndexScope.IndexName, new SuggestRequest("x", "missing"))).Failure?.Code);
        Assert.Equal("invalid_suggest_request", (await scope.Server.SuggestAsync(IndexScope.IndexName, new SuggestRequest("x", "brand", Size: 51))).Failure?.Code);
        Assert.Equal("invalid_suggest_request", (await scope.Server.SuggestAsync(IndexScope.IndexName, new SuggestRequest("x", "brand", MaxEdits: 3))).Failure?.Code);
        Assert.Equal("index_not_found", (await scope.Server.SuggestAsync("missing", new SuggestRequest("x", "brand"))).Failure?.Code);
    }

    #endregion

    #region Rank evaluation

    [Fact]
    public async Task RankEvaluationComputesEachMetricAndReportsUnratedHits()
    {
        await using IndexScope scope = await OpenAsync();
        // brand:peak finds b and c; b and a are rated relevant, so one of the two relevant documents is found.
        RatedQuery partial = new("partial", new TermQueryDefinition("brand", "peak"), [new RatedDocument("b", 2), new RatedDocument("a", 1)]);
        RatedQuery perfect = new("perfect", new TermQueryDefinition("brand", "peak"), [new RatedDocument("b", 1), new RatedDocument("c", 1)]);

        RankEvaluationResponse precision = (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([partial], RankMetric.PrecisionAtK, K: 2))).Value!;
        Assert.Equal(0.5, precision.Score, 6);
        Assert.Equal(["c"], Assert.Single(precision.Details).UnratedDocuments);

        Assert.Equal(0.5, (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([partial], RankMetric.RecallAtK, K: 2))).Value!.Score, 6);
        Assert.Equal(1.0, (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([perfect], RankMetric.MeanReciprocalRank, K: 2))).Value!.Score, 6);
        Assert.Equal(1.0, (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([perfect], RankMetric.NormalisedDiscountedCumulativeGain, K: 2))).Value!.Score, 6);
        // Raising the threshold makes a's rating of 1 irrelevant, so recall is one of one.
        Assert.Equal(1.0, (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([partial], RankMetric.RecallAtK, K: 2, RelevantRatingThreshold: 2))).Value!.Score, 6);

        RatedQuery broken = new("broken", new TermQueryDefinition("missing", "x"), []);
        RankEvaluationResponse mixed = (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([partial, broken], RankMetric.PrecisionAtK, K: 2))).Value!;
        Assert.Equal(0.5, mixed.Score, 6);
        Assert.NotNull(mixed.Details.Single(detail => detail.Id == "broken").Failure);

        Assert.Equal("invalid_rank_evaluation_request", (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([]))).Failure?.Code);
        Assert.Equal("invalid_rank_evaluation_request", (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([partial, partial]))).Failure?.Code);
        Assert.Equal("invalid_rank_evaluation_request", (await scope.Server.EvaluateRankingAsync(IndexScope.IndexName, new RankEvaluationRequest([partial], K: 0))).Failure?.Code);
    }

    #endregion

    private static async Task<IndexScope> OpenAsync()
    {
        IndexScope scope = await IndexScope.OpenAsync(
        [
            new IndexFieldDefinition("brand", IndexFieldType.Keyword, true, true),
            new IndexFieldDefinition("title", IndexFieldType.Text, true, true),
            new IndexFieldDefinition("price", IndexFieldType.Double, true, true),
        ]);
        await scope.IndexAsync(
            ("a", """{"brand":"swift","title":"running shoes","price":60}"""),
            ("b", """{"brand":"peak","title":"trail running boots","price":90}"""),
            ("c", """{"brand":"peak","title":"hiking shoes","price":120}"""),
            ("d", """{"brand":"swift","title":"socks","price":5}"""));
        return scope;
    }
}
