using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;

namespace Rowles.LeanCorpus.Server.Abstractions.Tests;

[Area(TestArea.Server)]
public sealed class SerialisationTests
{
    public static TheoryData<QueryDefinition, Type> CommunityQueries => new()
    {
        { new QueryStringDefinition("text"), typeof(QueryStringDefinition) },
        { new TermQueryDefinition("title", "text"), typeof(TermQueryDefinition) },
        { new BooleanQueryDefinition(Must: [new TermQueryDefinition("title", "text")]), typeof(BooleanQueryDefinition) },
        { new PhraseQueryDefinition("title", ["one", "two"]), typeof(PhraseQueryDefinition) },
        { new PrefixQueryDefinition("title", "pre"), typeof(PrefixQueryDefinition) },
        { new WildcardQueryDefinition("title", "t*"), typeof(WildcardQueryDefinition) },
        { new RegexpQueryDefinition("title", "t.*"), typeof(RegexpQueryDefinition) },
        { new SpanNearQueryDefinition([new TermQueryDefinition("title", "one"), new TermQueryDefinition("title", "two")], 1, true), typeof(SpanNearQueryDefinition) },
        { new VectorQueryDefinition("embedding", [1f, 0f], 5), typeof(VectorQueryDefinition) },
        { new MatchAllQueryDefinition(), typeof(MatchAllQueryDefinition) },
        { new MatchNoneQueryDefinition(), typeof(MatchNoneQueryDefinition) },
        { new MatchQueryDefinition("title", "quick fox", MatchOperator.And, null, 1), typeof(MatchQueryDefinition) },
        { new MultiMatchQueryDefinition(["title", "summary"], "fox", MultiMatchType.CombinedFields), typeof(MultiMatchQueryDefinition) },
        { new RangeQueryDefinition("year", "2001", "2026", IncludeTo: false), typeof(RangeQueryDefinition) },
        { new TermsQueryDefinition("category", ["a", "b"]), typeof(TermsQueryDefinition) },
        { new ExistsQueryDefinition("price"), typeof(ExistsQueryDefinition) },
        { new FuzzyQueryDefinition("category", "teck", 1), typeof(FuzzyQueryDefinition) },
        { new DisMaxQueryDefinition([new TermQueryDefinition("title", "a"), new TermQueryDefinition("title", "b")], 0.3f), typeof(DisMaxQueryDefinition) },
        { new ConstantScoreQueryDefinition(new TermQueryDefinition("title", "a"), 2f), typeof(ConstantScoreQueryDefinition) },
        { new FunctionScoreQueryDefinition(new MatchAllQueryDefinition(), "year", FunctionScoreMode.Replace), typeof(FunctionScoreQueryDefinition) },
        { new MoreLikeThisQueryDefinition("doc", ["title"]), typeof(MoreLikeThisQueryDefinition) },
        { new HybridQueryDefinition([new MatchQueryDefinition("title", "fox"), new VectorQueryDefinition("embedding", [1f, 0f], 5)]), typeof(HybridQueryDefinition) },
        { new IntervalsQueryDefinition("title", new IntervalsAllOfRule([new IntervalsMatchRule("quick"), new IntervalsAnyOfRule([new IntervalsMatchRule("fox")])])), typeof(IntervalsQueryDefinition) },
    };

    [Fact]
    public void IntervalsRulesAndEnumsRoundTripByName()
    {
        SearchRequest request = new(new IntervalsQueryDefinition("title", new IntervalsAllOfRule([new IntervalsMatchRule("quick fox", Ordered: false, MaxGaps: 2)], MaxGaps: 3)));
        string json = JsonSerializer.Serialize(request, ServerJsonSerialiserContext.Default.SearchRequest);
        Assert.Contains("\"kind\":\"allOf\"", json, StringComparison.Ordinal);

        IntervalsQueryDefinition query = Assert.IsType<IntervalsQueryDefinition>(JsonSerializer.Deserialize(json, ServerJsonSerialiserContext.Default.SearchRequest)!.Query);
        IntervalsAllOfRule allOf = Assert.IsType<IntervalsAllOfRule>(query.Rule);
        Assert.Equal(3, allOf.MaxGaps);
        IntervalsMatchRule match = Assert.IsType<IntervalsMatchRule>(Assert.Single(allOf.Rules));
        Assert.False(match.Ordered);

        string matchJson = JsonSerializer.Serialize(new SearchRequest(new MatchQueryDefinition("title", "a b", MatchOperator.And)), ServerJsonSerialiserContext.Default.SearchRequest);
        Assert.Contains("\"operator\":\"And\"", matchJson, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(CommunityQueries), DisableDiscoveryEnumeration = true)]
    public void EveryCommunityQueryDiscriminatorRoundTrips(QueryDefinition query, Type expectedType)
    {
        SearchRequest request = new(query);
        string json = JsonSerializer.Serialize(request, ServerJsonSerialiserContext.Default.SearchRequest);
        SearchRequest? roundTrip = JsonSerializer.Deserialize(json, ServerJsonSerialiserContext.Default.SearchRequest);

        Assert.NotNull(roundTrip);
        Assert.IsType(expectedType, roundTrip.Query);
    }
}
