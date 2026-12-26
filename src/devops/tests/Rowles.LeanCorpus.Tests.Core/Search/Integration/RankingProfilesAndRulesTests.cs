using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Ranking;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class RankingProfilesAndRulesTests : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "lc_ranking_");
    public RankingProfilesAndRulesTests() => Directory.CreateDirectory(_path);
    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_path);

    [Fact]
    public void Rules_NormaliseExactTextAndRespectPriority()
    {
        using var searcher = CreateSearcher();
        var rules = new QueryRuleSet([
            new QueryRule("earlier", 1, new QueryRuleMatch("quick fox"), [new ScoreQueryRuleAction([0], 0f)]),
            new QueryRule("later", 2, new QueryRuleMatch("QUICK   FOX"), [new ScoreQueryRuleAction([1], 4f)])]);
        var result = searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), 3, new RankingProfile("web", "1"), rules, new RankingRequestContext(" Quick fox ")));
        Assert.Equal(["high", "medium", "low"], Ids(searcher, result));
        Assert.Equal(["later", "earlier"], result.MatchedRuleIds);
    }

    [Fact]
    public void Rules_FilterBeforeRetrievalAndPinsUseAbsolutePositions()
    {
        using var searcher = CreateSearcher();
        var rule = new QueryRule("curated", 10, new QueryRuleMatch("quick"), [
            new FilterQueryRuleAction(new TermQuery("category", "public")),
            new PinQueryRuleAction(new Dictionary<int, int> { [0] = 1 })]);
        var result = searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), 3, new RankingProfile("web", "1"), new QueryRuleSet([rule]), new RankingRequestContext("quick")));
        Assert.Equal(["low", "high"], Ids(searcher, result));
        Assert.Equal(2, result.TopDocs.TotalHits);

        // The best document of all does not take the only place from the one that the filter wants.
        var hidden = new QueryRule("hidden", 10, new QueryRuleMatch("quick"), [new FilterQueryRuleAction(new TermQuery("category", "private"))]);
        result = searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), 1, new RankingProfile("web", "1"), new QueryRuleSet([hidden]), new RankingRequestContext("quick")));
        Assert.Equal(["medium"], Ids(searcher, result));
    }

    [Theory]
    [InlineData(int.MaxValue, "high", "low", "medium")]
    [InlineData(4, "high", "low", "medium")]
    [InlineData(3, "high", "low", "medium")]
    [InlineData(2, "high", "medium", "low")]
    [InlineData(1, "medium", "high", "low")]
    public void Pins_PastTheEndMoveUpWithoutTakingRoom(int position, params string[] expected)
    {
        using var searcher = CreateSearcher();
        var rule = new QueryRule("curated", 10, new QueryRuleMatch("quick"), [new PinQueryRuleAction(new Dictionary<int, int> { [2] = position })]);
        var result = searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), int.MaxValue, new RankingProfile("web", "1"), new QueryRuleSet([rule]), new RankingRequestContext("quick")));
        Assert.Equal(expected, Ids(searcher, result));
    }

    [Theory]
    [InlineData(3, "high", "medium", "low")]
    [InlineData(2, "high", "low")]
    [InlineData(1, "high")]
    public void Pipeline_AppliesNumericFunctionWithinCandidateBudget(int budget, params string[] expected)
    {
        using var searcher = CreateSearcher();
        var query = new TermQuery("body", "quick");
        var plain = searcher.Search(query, 3);
        var pipeline = new RankingPipeline([new ScoreFunctionStage("rank", DoubleValuesSource.FromDoubleField("rank"), RankingScoreCombination.Add, budget)]);

        var result = searcher.Search(new RankingSearchRequest(query, 3, new RankingProfile("web", "1", pipeline)));

        // Only so many of the best documents go on to the stage, and the others are left out.
        double[] ranks = [1, 10, 5];
        Assert.Equal(expected, Ids(searcher, result));
        Assert.Equal(plain.ScoreDocs.Take(budget).Select(hit => (hit.DocId, Math.Round(hit.Score + ranks[hit.DocId], 4))).Order(),
            result.TopDocs.ScoreDocs.Select(static hit => (hit.DocId, Math.Round(hit.Score, 4))).Order());
    }

    [Fact]
    public void RulesetAndProfileChangesProduceDifferentCompatibilityIdentities()
    {
        using var searcher = CreateSearcher(cache: true);
        var first = searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), 2, new RankingProfile("web", "1"), context: new RankingRequestContext(safeCacheIdentity: "safe")));
        var second = searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), 2, new RankingProfile("web", "2"), context: new RankingRequestContext(safeCacheIdentity: "safe")));
        var changedRules = new QueryRuleSet([new QueryRule("x", 1, new QueryRuleMatch(), [new ScoreQueryRuleAction([0], 0f)])]);
        var third = searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), 2, new RankingProfile("web", "2"), changedRules, new RankingRequestContext(safeCacheIdentity: "safe")));
        Assert.NotEqual(first.CompatibilityIdentity, second.CompatibilityIdentity);
        Assert.NotEqual(second.CompatibilityIdentity, third.CompatibilityIdentity);
        // The same rule with another action is another rule.
        var editedRules = new QueryRuleSet([new QueryRule("x", 1, new QueryRuleMatch(), [new ScoreQueryRuleAction([0], 2f)])]);
        var fourth = searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), 2, new RankingProfile("web", "2"), editedRules, new RankingRequestContext(safeCacheIdentity: "safe")));
        Assert.NotEqual(third.CompatibilityIdentity, fourth.CompatibilityIdentity);
    }

    [Fact]
    public void ProfileRejectsSimilarityThatDoesNotMatchSearcher()
    {
        using var searcher = CreateSearcher();
        var profile = new RankingProfile("web", "1", defaultSimilarity: new Bm25PlusSimilarity());
        Assert.Throws<InvalidOperationException>(() => searcher.Search(new RankingSearchRequest(new TermQuery("body", "quick"), 1, profile)));
    }

    [Fact]
    public void ProfileAndRules_DoNotChangeWithTheirInputs()
    {
        var weights = new Dictionary<string, float> { ["title"] = 2f };
        var profile = new RankingProfile("web", "1", fieldWeights: weights);
        weights["title"] = 9f;
        var actions = new List<QueryRuleAction> { new ScoreQueryRuleAction([0], 2f) };
        var rules = new List<QueryRule> { new("a", 1, new QueryRuleMatch(), actions) };
        var set = new QueryRuleSet(rules);
        rules.Clear();
        actions.Clear();
        Assert.Equal(2f, profile.FieldWeights["title"]);
        Assert.Single(Assert.Single(set.Rules).Actions);
    }

    private IndexSearcher CreateSearcher(bool cache = false)
    {
        var directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            Add(writer, "low", "quick", "public", 1);
            Add(writer, "high", "quick quick", "public", 10);
            Add(writer, "medium", "quick", "private", 5);
            writer.Commit();
        }
        return new IndexSearcher(directory, new IndexSearcherConfig { EnableQueryCache = cache });
    }
    private static void Add(IndexWriter writer, string id, string body, string category, double rank)
    { var document = new LeanDocument(); document.Add(new StringField("id", id)); document.Add(new TextField("body", body)); document.Add(new StringField("category", category)); document.Add(new NumericField("rank", rank)); writer.AddDocument(document); }
    private static string[] Ids(IndexSearcher searcher, RankingSearchResult result) => result.TopDocs.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).ToArray();
}
