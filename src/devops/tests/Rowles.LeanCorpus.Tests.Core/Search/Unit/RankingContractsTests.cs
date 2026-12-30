using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Ranking;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>When a ranking rule applies, in which order, and which settings are refused.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class RankingContractsTests
{
    private static readonly DateTimeOffset s_noon = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly QueryRuleMatch s_any = new();

    [Fact(DisplayName = "Ranking profiles identify the argument with an invalid weight")]
    public void Profile_InvalidWeightNamesFieldWeights()
    {
        var weights = new Dictionary<string, float> { ["title"] = 0 };
        Assert.Throws<ArgumentOutOfRangeException>("fieldWeights", () => new RankingProfile("p", "1", fieldWeights: weights));
    }

    [Fact(DisplayName = "Ranking profiles identify the argument with a missing similarity")]
    public void Profile_NullSimilarityNamesFieldSimilarities()
    {
        var similarities = new Dictionary<string, ISimilarity> { ["title"] = null! };
        Assert.Throws<ArgumentNullException>("fieldSimilarities", () => new RankingProfile("p", "1", fieldSimilarities: similarities));
    }

    [Theory(DisplayName = "Ranking Rules: A rule applies from its start up to, but not at, its end")]
    [InlineData(null, null, true)]
    [InlineData(0, null, true)]
    [InlineData(1, null, false)]
    [InlineData(-1, 1, true)]
    [InlineData(null, 1, true)]
    [InlineData(null, 0, false)]
    [InlineData(0, 0, false)]
    [InlineData(-2, -1, false)]
    public void Rule_AppliesInsideItsWindow(int? starts, int? ends, bool applies)
    {
        var rule = new QueryRule("r", 0, s_any, [], startsAt: s_noon + Ticks(starts), endsAt: s_noon + Ticks(ends));
        Assert.Equal(applies, Applies(rule, new RankingRequestContext()));
        // The same moment, told in another time zone.
        Assert.Equal(applies, new QueryRuleSet([rule]).Resolve(new RankingRequestContext(), "p", s_noon.ToOffset(TimeSpan.FromHours(9))).Count == 1);
        var disabled = new QueryRule("r", 0, s_any, [], enabled: false, startsAt: rule.StartsAt, endsAt: rule.EndsAt);
        Assert.False(Applies(disabled, new RankingRequestContext()));

        static TimeSpan? Ticks(int? ticks) => ticks is { } value ? TimeSpan.FromTicks(value) : null;
    }

    [Fact(DisplayName = "Ranking Rules: Every condition must hold")]
    public void Rule_NeedsEveryCondition()
    {
        var match = new QueryRuleMatch(" Red\tAPPLE ", "p", "en", ["new", "sale"], new Dictionary<string, string> { ["shop"] = "one", ["tier"] = "gold" });
        var rule = new QueryRule("r", 0, match, []);
        Assert.True(Applies(rule, Context()));
        Assert.True(Applies(rule, Context(query: "red   \uff41pple")));
        Assert.False(Applies(rule, Context(query: "red apples")));
        Assert.False(Applies(rule, Context(query: null)));
        Assert.False(Applies(rule, Context(locale: "EN")));
        Assert.False(Applies(rule, Context(locale: null)));
        Assert.False(Applies(rule, Context(tags: ["new"])));
        Assert.False(Applies(rule, Context(tags: ["NEW", "sale"])));
        Assert.True(Applies(rule, Context(tags: ["new", "sale", "more"])));
        Assert.False(Applies(rule, Context(tier: "Gold")));
        Assert.False(Applies(rule, Context(tier: null)));
        Assert.Empty(new QueryRuleSet([rule]).Resolve(Context(), "P", s_noon));

        // Without conditions a rule applies to any request, also one without a text.
        Assert.True(Applies(new QueryRule("r", 0, s_any, []), new RankingRequestContext()));
        // An empty text is a condition of its own.
        var empty = new QueryRule("r", 0, new QueryRuleMatch(" "), []);
        Assert.True(Applies(empty, new RankingRequestContext()));
        Assert.False(Applies(empty, Context()));

        static RankingRequestContext Context(string? query = "red apple", string? locale = "en", string[]? tags = null, string? tier = "gold")
        {
            var values = new Dictionary<string, string> { ["shop"] = "one" };
            if (tier is not null)
                values["tier"] = tier;
            return new RankingRequestContext(query, locale, tags ?? ["sale", "new"], values);
        }
    }

    [Fact(DisplayName = "Ranking Rules: Rules apply by priority, then by name")]
    public void Rules_ApplyByPriorityThenName()
    {
        QueryRule[] rules = [Rule("b", 1), Rule("a", 1), Rule("z", 9), Rule("B", 1), Rule("m", -3)];
        var set = new QueryRuleSet(rules, maximumRules: 5);
        Assert.Equal(["z", "B", "a", "b", "m"], set.Resolve(new RankingRequestContext(), "p", s_noon).Select(static rule => rule.Id));
        Assert.Equal(set.Fingerprint, new QueryRuleSet(rules.Reverse()).Fingerprint);
        Assert.Throws<ArgumentException>(() => new QueryRuleSet(rules, maximumRules: 4));
        Assert.Throws<ArgumentException>(() => new QueryRuleSet([Rule("a", 1), Rule("a", 2)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueryRuleSet([], maximumRules: 0));
        Assert.Throws<ArgumentNullException>(() => new QueryRuleSet(null!));
        Assert.Empty(new QueryRuleSet([], maximumRules: 1).Rules);

        static QueryRule Rule(string id, int priority) => new(id, priority, s_any, []);
    }

    [Fact(DisplayName = "Ranking Rules: A rule and a request keep what they were given")]
    public void RulesAndRequests_KeepWhatTheyWereGiven()
    {
        var documents = new List<int> { 1 };
        var positions = new Dictionary<int, int> { [1] = 1 };
        var tags = new List<string> { "sale" };
        var values = new Dictionary<string, string> { ["shop"] = "one" };
        var weights = new Dictionary<string, float> { ["title"] = 2 };
        var rule = new QueryRule("r", 0, new QueryRuleMatch(requiredTags: tags, requiredValues: values),
            [new ScoreQueryRuleAction(documents, 2), new PinQueryRuleAction(positions)]);
        var context = new RankingRequestContext(tags: tags, values: values);
        var profile = new RankingProfile("p", "1", fieldWeights: weights);
        documents.Add(2);
        positions[2] = 2;
        tags.Add("other");
        values["shop"] = "two";
        weights["title"] = 5;
        Assert.Equal([1], Assert.IsType<ScoreQueryRuleAction>(rule.Actions[0]).DocumentIds);
        Assert.Equal([1], Assert.IsType<PinQueryRuleAction>(rule.Actions[1]).Positions.Keys);
        Assert.Equal(["sale"], rule.Match.RequiredTags);
        Assert.Equal(("one", "one"), (rule.Match.RequiredValues["shop"], context.Values["shop"]));
        Assert.Equal(["sale"], context.Tags);
        Assert.Equal(2f, profile.FieldWeights["title"]);
    }

    [Fact(DisplayName = "Ranking Profile: Settings that cannot work are refused")]
    public void SettingsThatCannotWork_AreRefused()
    {
        foreach (string? blank in new[] { null, "", " " })
        {
            Assert.Equal("name", Assert.Throws<ArgumentException>(() => new RankingProfile(blank!, "1")).ParamName);
            Assert.Equal("version", Assert.Throws<ArgumentException>(() => new RankingProfile("p", blank!)).ParamName);
            Assert.Equal("id", Assert.Throws<ArgumentException>(() => new QueryRule(blank!, 0, s_any, [])).ParamName);
            Assert.Equal("identity", Assert.Throws<ArgumentException>(() => Stage(blank!)).ParamName);
        }
        Assert.Throws<ArgumentException>(() => new RankingProfile("p", "1", fieldWeights: new Dictionary<string, float> { [" "] = 1 }));
        Assert.Throws<ArgumentException>(() => new RankingProfile("p", "1", fieldSimilarities: new Dictionary<string, ISimilarity> { [""] = Bm25Similarity.Instance }));
        Assert.Throws<ArgumentNullException>(() => new RankingProfile("p", "1", fieldSimilarities: new Dictionary<string, ISimilarity> { ["f"] = null! }));
        foreach (float weight in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => new RankingProfile("p", "1", fieldWeights: new Dictionary<string, float> { ["f"] = weight }));
        Assert.Equal(float.Epsilon, new RankingProfile("p", "1", fieldWeights: new Dictionary<string, float> { ["f"] = float.Epsilon }).FieldWeights["f"]);

        Assert.Throws<ArgumentException>(() => new QueryRule("r", 0, s_any, [], startsAt: s_noon, endsAt: s_noon.AddTicks(-1)));
        Assert.Throws<ArgumentNullException>(() => new QueryRule("r", 0, null!, []));
        Assert.Throws<ArgumentNullException>(() => new QueryRule("r", 0, s_any, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => Stage("s", budget: 0));
        Assert.Equal(1, Stage("s", budget: 1).CandidateBudget);
        Assert.Throws<ArgumentNullException>(() => new RankingPipeline(null!));
        Assert.Throws<ArgumentException>(() => new RankingPipeline([Stage("s"), Stage("s", budget: 9)]));
        Assert.Equal(["s", "S"], new RankingPipeline([Stage("s"), Stage("S")]).Stages.Select(static stage => stage.Identity));

        var query = new TermQuery("f", "a");
        var profile = new RankingProfile("p", "1");
        Assert.Throws<ArgumentNullException>(() => new RankingSearchRequest(null!, 1, profile));
        Assert.Throws<ArgumentNullException>(() => new RankingSearchRequest(query, 1, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RankingSearchRequest(query, 0, profile));
        Assert.Equal((s_noon, ""), (new RankingSearchRequest(query, 1, profile, now: s_noon).Now, new RankingSearchRequest(query, 1, profile).Context.ExactQueryIdentity));

        static RankingStage Stage(string identity, int budget = 5)
            => new QueryRescorerStage(identity, new QueryRescorer(new TermQuery("f", "a")), budget);
    }

    private static bool Applies(QueryRule rule, RankingRequestContext context)
        => new QueryRuleSet([rule]).Resolve(context, "p", s_noon).Count == 1;
}
