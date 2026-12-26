using System.Reflection;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Queries;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Contains unit tests for Query Builder.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class QueryBuilderTests
{
    [Fact(DisplayName = "Term: Creates Term Query")]
    public void Term_CreatesTermQuery()
    {
        var q = QueryBuilder.Term("body", "hello");
        Assert.Equal("body", q.Field);
        Assert.Equal("hello", q.Term);
    }

    [Fact(DisplayName = "Phrase: Creates Phrase Query")]
    public void Phrase_CreatesPhraseQuery()
    {
        var q = QueryBuilder.Phrase("body", "quick", "fox");
        Assert.Equal("body", q.Field);
        Assert.Equal(new[] { "quick", "fox" }, q.Terms);
    }

    [Fact(DisplayName = "Bool: QueryBuilder reuses the public BooleanQuery builder")]
    public void Bool_UsesExistingPublicBuilder()
    {
        Assembly assembly = typeof(QueryBuilder).Assembly;

        Assert.Null(assembly.GetType("Rowles.LeanCorpus.Search.Parsing.BooleanQueryBuilder"));

        var method = typeof(QueryBuilder).GetMethod(nameof(QueryBuilder.Bool));
        Assert.NotNull(method);
        Assert.Equal(
            typeof(Action<BooleanQuery.Builder>),
            method!.GetParameters()[0].ParameterType);

        BooleanQuery.Builder? given = null;
        QueryBuilder.Bool(builder => given = builder);
        Assert.NotNull(given);
    }

    [Fact(DisplayName = "Bool: Builder Creates Valid Boolean Query")]
    public void Bool_Builder_CreatesValidBooleanQuery()
    {
        var title = QueryBuilder.Term("title", "hello");
        var body = QueryBuilder.Term("body", "world");
        var status = QueryBuilder.Term("status", "deleted");

        var q = QueryBuilder.Bool(b => b.Add(title, Occur.Must).Add(body, Occur.Should).Add(status, Occur.MustNot));

        AssertClauses(q, (title, Occur.Must), (body, Occur.Should), (status, Occur.MustNot));
    }

    [Fact(DisplayName = "With Boost: Sets Boost And Returns Same Query")]
    public void WithBoost_SetsBoostAndReturnsSameQuery()
    {
        var q = QueryBuilder.Term("body", "hello");
        Assert.Same(q, q.WithBoost(2.5f));
        Assert.Equal(2.5f, q.Boost);
    }

    [Fact(DisplayName = "And: Combines Queries With Must")]
    public void And_CombinesQueriesWithMust()
    {
        var left = QueryBuilder.Term("body", "hello");
        var right = QueryBuilder.Term("body", "world");

        AssertClauses(left.And(right), (left, Occur.Must), (right, Occur.Must));
    }

    [Fact(DisplayName = "Or: Combines Queries With Should")]
    public void Or_CombinesQueriesWithShould()
    {
        var left = QueryBuilder.Term("body", "hello");
        var right = QueryBuilder.Term("body", "world");

        AssertClauses(left.Or(right), (left, Occur.Should), (right, Occur.Should));
    }

    [Fact(DisplayName = "Not: Creates Must And Must Not Clauses")]
    public void Not_CreatesMustAndMustNotClauses()
    {
        var main = QueryBuilder.Term("body", "hello");
        var excluded = QueryBuilder.Term("status", "deleted");

        AssertClauses(main.Not(excluded), (main, Occur.Must), (excluded, Occur.MustNot));
    }

    [Fact(DisplayName = "Dis Max: Combines Disjuncts")]
    public void DisMax_CombinesDisjuncts()
    {
        var title = QueryBuilder.Term("title", "hello");
        var body = QueryBuilder.Term("body", "hello");

        var q = QueryBuilder.DisMax(0.1f, title, body);

        Assert.Equal([title, body], q.Disjuncts);
        Assert.Equal(0.1f, q.TieBreakerMultiplier);
    }

    [Fact(DisplayName = "Range: Creates Range Query")]
    public void Range_CreatesRangeQuery()
    {
        Assert.Equal(new RangeQuery("price", 10, 100, includeMin: true, includeMax: true), QueryBuilder.Range("price", 10, 100));
    }

    private static void AssertClauses(BooleanQuery query, params (Query Query, Occur Occur)[] expected)
        => Assert.Equal(expected, query.Clauses.Select(static clause => (clause.Query, clause.Occur)));
}
