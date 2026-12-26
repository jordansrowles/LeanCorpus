using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Search.Queries;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Unit tests covering Equals, GetHashCode, and property accessors for query types
/// that were missing coverage: FuzzyQuery, PrefixQuery, RegexpQuery, RangeQuery,
/// TermRangeQuery, GeoBoundingBoxQuery, GeoDistanceQuery, and FunctionScoreQuery.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class QueryEqualityGapsTests
{
    #region FuzzyQuery

    /// <summary>Verifies FuzzyQuery exposes Field, Term, MaxEdits, and MaxExpansions.</summary>
    [Fact(DisplayName = "FuzzyQuery: Properties Reflect Constructor Arguments")]
    public void FuzzyQuery_Properties_ReflectConstructorArguments()
    {
        var q = new FuzzyQuery("title", "search", maxEdits: 1, maxExpansions: 32);
        Assert.Equal("title", q.Field);
        Assert.Equal("search", q.Term);
        Assert.Equal(1, q.MaxEdits);
        Assert.Equal(32, q.MaxExpansions);
    }

    /// <summary>Queries of one type that each differ from the first in one way.</summary>
    private static Query[][] QueryVariants() =>
    [
        [
            new FuzzyQuery("f", "word", 2, 64), new FuzzyQuery("g", "word", 2, 64), new FuzzyQuery("f", "ward", 2, 64),
            new FuzzyQuery("f", "word", 1, 64), new FuzzyQuery("f", "word", 2, 32), new FuzzyQuery("f", "word", 2, 64) { Boost = 2 },
        ],
        [new PrefixQuery("f", "abc"), new PrefixQuery("g", "abc"), new PrefixQuery("f", "abd"), new PrefixQuery("f", "abc") { Boost = 2 }],
        [new RegexpQuery("f", "^abc"), new RegexpQuery("g", "^abc"), new RegexpQuery("f", "^abd"), new RegexpQuery("f", "^abc") { Boost = 2 }],
        [Span("a"), new SpanTermQuery("g", "a"), Span("b"), new SpanTermQuery("f", "a") { Boost = 2 }],
        [
            new SpanOrQuery(Span("a"), Span("b")), new SpanOrQuery(Span("a"), Span("c")), new SpanOrQuery(Span("a")),
            new SpanOrQuery(Span("a"), Span("b")) { Boost = 2 },
        ],
        [
            new SpanNotQuery(Span("a"), Span("b")), new SpanNotQuery(Span("c"), Span("b")), new SpanNotQuery(Span("a"), Span("c")),
            new SpanNotQuery(Span("b"), Span("a")), new SpanNotQuery(Span("a"), Span("b")) { Boost = 2 },
        ],
        [
            Boolean(("x", Occur.Must), ("y", Occur.Should)), Boolean(("x", Occur.Must), ("z", Occur.Should)),
            Boolean(("x", Occur.Must), ("y", Occur.Must)), Boolean(("x", Occur.Must)),
            Boolean(("x", Occur.Must), ("y", Occur.Should), ("y", Occur.MustNot)),
        ],
    ];

    private static SpanTermQuery Span(string term) => new("f", term);

    private static BooleanQuery Boolean(params (string Term, Occur Occur)[] clauses)
    {
        var builder = new BooleanQuery.Builder();
        foreach (var (term, occur) in clauses)
            builder.Add(new TermQuery("f", term), occur);
        return builder.Build();
    }

    [Fact(DisplayName = "Query equality: equal only when every part is equal")]
    public void Queries_AreEqualOnlyWhenEveryPartIsEqual()
    {
        foreach (var (first, second) in QueryVariants().Zip(QueryVariants()))
        {
            for (int i = 0; i < first.Length; i++)
            {
                Assert.Equal(first[i].GetHashCode(), second[i].GetHashCode());
                for (int j = 0; j < second.Length; j++)
                    Assert.True(first[i].Equals(second[j]) == (i == j), $"{first[i].GetType().Name} {i} and {j}");
            }
        }
    }

    /// <summary>Verifies FuzzyQuery instances differ when MaxEdits differs.</summary>
    [Fact(DisplayName = "FuzzyQuery: Differ By MaxEdits")]
    public void FuzzyQuery_DifferByMaxEdits_NotEqual()
    {
        var a = new FuzzyQuery("f", "word", 1, 64);
        var b = new FuzzyQuery("f", "word", 2, 64);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies FuzzyQuery instances differ when MaxExpansions differs.</summary>
    [Fact(DisplayName = "FuzzyQuery: Differ By MaxExpansions")]
    public void FuzzyQuery_DifferByMaxExpansions_NotEqual()
    {
        var a = new FuzzyQuery("f", "word", 2, 32);
        var b = new FuzzyQuery("f", "word", 2, 64);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies FuzzyQuery.Equals returns false for null.</summary>
    [Fact(DisplayName = "FuzzyQuery: Not Equal To Null")]
    public void FuzzyQuery_NotEqualToNull()
    {
        var q = new FuzzyQuery("f", "word");
        Assert.False(q.Equals((object?)null));
    }

    /// <summary>Verifies FuzzyQuery rejects edit distances outside its documented range.</summary>
    [Theory(DisplayName = "FuzzyQuery: Rejects Unsupported MaxEdits")]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(1000)]
    public void FuzzyQuery_UnsupportedMaxEdits_Throws(int maxEdits)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => new FuzzyQuery("body", "term", maxEdits));

        Assert.Equal("maxEdits", exception.ParamName);
    }

    /// <summary>Verifies FuzzyQuery accepts all documented edit distances.</summary>
    [Theory(DisplayName = "FuzzyQuery: Accepts Supported MaxEdits")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FuzzyQuery_SupportedMaxEdits_AreAccepted(int maxEdits)
    {
        var query = new FuzzyQuery("body", "term", maxEdits);

        Assert.Equal(maxEdits, query.MaxEdits);
    }

    /// <summary>Verifies FuzzyQuery rejects a nonpositive expansion limit.</summary>
    [Theory(DisplayName = "FuzzyQuery: Rejects Nonpositive MaxExpansions")]
    [InlineData(0)]
    [InlineData(-1)]
    public void FuzzyQuery_NonpositiveMaxExpansions_Throws(int maxExpansions)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => new FuzzyQuery("body", "term", maxExpansions: maxExpansions));

        Assert.Equal("maxExpansions", exception.ParamName);
    }

    #endregion

    #region PrefixQuery

    /// <summary>Verifies PrefixQuery exposes Field and Prefix.</summary>
    [Fact(DisplayName = "PrefixQuery: Properties Reflect Constructor Arguments")]
    public void PrefixQuery_Properties_ReflectConstructorArguments()
    {
        var q = new PrefixQuery("content", "pre");
        Assert.Equal("content", q.Field);
        Assert.Equal("pre", q.Prefix);
    }

    /// <summary>Verifies PrefixQuery instances differ when Prefix differs.</summary>
    [Fact(DisplayName = "PrefixQuery: Differ By Prefix")]
    public void PrefixQuery_DifferByPrefix_NotEqual()
    {
        var a = new PrefixQuery("f", "abc");
        var b = new PrefixQuery("f", "xyz");
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies PrefixQuery instances differ when Field differs.</summary>
    [Fact(DisplayName = "PrefixQuery: Differ By Field")]
    public void PrefixQuery_DifferByField_NotEqual()
    {
        var a = new PrefixQuery("f1", "abc");
        var b = new PrefixQuery("f2", "abc");
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies PrefixQuery is not equal to a different type.</summary>
    [Fact(DisplayName = "PrefixQuery: Not Equal To Different Type")]
    public void PrefixQuery_NotEqualToDifferentType()
    {
        var q = new PrefixQuery("f", "abc");
        Assert.False(q.Equals("not a query"));
    }

    #endregion

    #region RegexpQuery

    /// <summary>Verifies RegexpQuery exposes Field and Pattern.</summary>
    [Fact(DisplayName = "RegexpQuery: Properties Reflect Constructor Arguments")]
    public void RegexpQuery_Properties_ReflectConstructorArguments()
    {
        var q = new RegexpQuery("body", "^hello");
        Assert.Equal("body", q.Field);
        Assert.Equal("^hello", q.Pattern);
    }

    /// <summary>Verifies RegexpQuery instances differ when Pattern differs.</summary>
    [Fact(DisplayName = "RegexpQuery: Differ By Pattern")]
    public void RegexpQuery_DifferByPattern_NotEqual()
    {
        var a = new RegexpQuery("f", "^abc");
        var b = new RegexpQuery("f", "^xyz");
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies RegexpQuery accepts RegexOptions parameter.</summary>
    [Fact(DisplayName = "RegexpQuery: Accepts RegexOptions")]
    public void RegexpQuery_AcceptsRegexOptions()
    {
        var q = new RegexpQuery("f", "^abc", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.Equal("^abc", q.Pattern);
    }

    #endregion

    #region RangeQuery

    /// <summary>Verifies RangeQuery exposes Field, Min, and Max.</summary>
    [Fact(DisplayName = "RangeQuery: Properties Reflect Constructor Arguments")]
    public void RangeQuery_Properties_ReflectConstructorArguments()
    {
        var q = new RangeQuery("price", 10.0, 99.99);
        Assert.Equal("price", q.Field);
        Assert.Equal(10.0, q.Min);
        Assert.Equal(99.99, q.Max);
    }

    /// <summary>Verifies two identical RangeQuery instances are equal.</summary>
    [Fact(DisplayName = "RangeQuery: Equal Instances Are Equal")]
    public void RangeQuery_EqualInstances_AreEqual()
    {
        QueryIdentity.AssertEquality(
            static () => new RangeQuery("f", 1.0, 5.0),
            new RangeQuery("g", 1.0, 5.0),
            new RangeQuery("f", 1.0, 5.0, includeMin: false),
            new RangeQuery("f", 1.0, 5.0, includeMax: false),
            new RangeQuery("f", 1.0, 5.0) { Boost = 2f });
    }

    /// <summary>Verifies RangeQuery instances differ when Min differs.</summary>
    [Fact(DisplayName = "RangeQuery: Differ By Min")]
    public void RangeQuery_DifferByMin_NotEqual()
    {
        var a = new RangeQuery("f", 1.0, 5.0);
        var b = new RangeQuery("f", 2.0, 5.0);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies RangeQuery instances differ when Max differs.</summary>
    [Fact(DisplayName = "RangeQuery: Differ By Max")]
    public void RangeQuery_DifferByMax_NotEqual()
    {
        var a = new RangeQuery("f", 1.0, 5.0);
        var b = new RangeQuery("f", 1.0, 9.0);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies RangeQuery.Equals returns false for null.</summary>
    [Fact(DisplayName = "RangeQuery: Not Equal To Null")]
    public void RangeQuery_NotEqualToNull()
    {
        var q = new RangeQuery("f", 0.0, 1.0);
        Assert.False(q.Equals((object?)null));
    }

    #endregion

    #region TermRangeQuery

    /// <summary>Verifies TermRangeQuery exposes all properties.</summary>
    [Fact(DisplayName = "TermRangeQuery: Properties Reflect Constructor Arguments")]
    public void TermRangeQuery_Properties_ReflectConstructorArguments()
    {
        var q = new TermRangeQuery("fruit", "apple", "mango", includeLower: false, includeUpper: false);
        Assert.Equal("fruit", q.Field);
        Assert.Equal("apple", q.LowerTerm);
        Assert.Equal("mango", q.UpperTerm);
        Assert.False(q.IncludeLower);
        Assert.False(q.IncludeUpper);
    }

    /// <summary>Verifies two identical TermRangeQuery instances are equal.</summary>
    [Fact(DisplayName = "TermRangeQuery: Equal Instances Are Equal")]
    public void TermRangeQuery_EqualInstances_AreEqual()
    {
        QueryIdentity.AssertEquality(
            static () => new TermRangeQuery("f", "a", "z"),
            new TermRangeQuery("g", "a", "z"),
            new TermRangeQuery("f", "b", "z"),
            new TermRangeQuery("f", "a", "y"),
            new TermRangeQuery("f", "a", "z") { Boost = 2f });
    }

    /// <summary>Verifies TermRangeQuery handles null bounds in equality check.</summary>
    [Fact(DisplayName = "TermRangeQuery: Null Bounds Equal")]
    public void TermRangeQuery_NullBounds_Equal()
    {
        QueryIdentity.AssertEquality(
            static () => new TermRangeQuery("f", null, null),
            new TermRangeQuery("g", null, null),
            new TermRangeQuery("f", "a", null),
            new TermRangeQuery("f", null, "z"),
            new TermRangeQuery("f", string.Empty, null),
            new TermRangeQuery("f", null, null, includeLower: false));
    }

    /// <summary>Verifies TermRangeQuery instances differ when IncludeLower differs.</summary>
    [Fact(DisplayName = "TermRangeQuery: Differ By IncludeLower")]
    public void TermRangeQuery_DifferByIncludeLower_NotEqual()
    {
        var a = new TermRangeQuery("f", "a", "z", includeLower: true);
        var b = new TermRangeQuery("f", "a", "z", includeLower: false);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies TermRangeQuery instances differ when IncludeUpper differs.</summary>
    [Fact(DisplayName = "TermRangeQuery: Differ By IncludeUpper")]
    public void TermRangeQuery_DifferByIncludeUpper_NotEqual()
    {
        var a = new TermRangeQuery("f", "a", "z", includeUpper: true);
        var b = new TermRangeQuery("f", "a", "z", includeUpper: false);
        Assert.NotEqual(a, b);
    }

    #endregion

    #region GeoBoundingBoxQuery

    /// <summary>Verifies GeoBoundingBoxQuery exposes all coordinate properties.</summary>
    [Fact(DisplayName = "GeoBoundingBoxQuery: Properties Reflect Constructor Arguments")]
    public void GeoBoundingBoxQuery_Properties_ReflectConstructorArguments()
    {
        var q = new GeoBoundingBoxQuery("loc", 10.0, 20.0, -30.0, 40.0);
        Assert.Equal("loc", q.Field);
        Assert.Equal(10.0, q.MinLat);
        Assert.Equal(20.0, q.MaxLat);
        Assert.Equal(-30.0, q.MinLon);
        Assert.Equal(40.0, q.MaxLon);
    }

    /// <summary>Verifies two identical GeoBoundingBoxQuery instances are equal.</summary>
    [Fact(DisplayName = "GeoBoundingBoxQuery: Equal Instances Are Equal")]
    public void GeoBoundingBoxQuery_EqualInstances_AreEqual()
    {
        QueryIdentity.AssertEquality(
            static () => new GeoBoundingBoxQuery("f", 1, 2, 3, 4),
            new GeoBoundingBoxQuery("g", 1, 2, 3, 4),
            new GeoBoundingBoxQuery("f", 1, 2, 3, 4) { Boost = 2f });
    }

    /// <summary>Verifies GeoBoundingBoxQuery instances differ when any coordinate differs.</summary>
    [Fact(DisplayName = "GeoBoundingBoxQuery: Differ By Coordinate")]
    public void GeoBoundingBoxQuery_DifferByCoordinate_NotEqual()
    {
        QueryIdentity.AssertEquality(
            static () => new GeoBoundingBoxQuery("f", 1, 2, 3, 4),
            new GeoBoundingBoxQuery("f", 0, 2, 3, 4),
            new GeoBoundingBoxQuery("f", 1, 5, 3, 4),
            new GeoBoundingBoxQuery("f", 1, 2, 0, 4),
            new GeoBoundingBoxQuery("f", 1, 2, 3, 5));
    }

    /// <summary>Verifies GeoBoundingBoxQuery throws when field is null.</summary>
    [Fact(DisplayName = "GeoBoundingBoxQuery: Null Field Throws")]
    public void GeoBoundingBoxQuery_NullField_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new GeoBoundingBoxQuery(null!, 1, 2, 3, 4));
    }

    #endregion

    #region GeoDistanceQuery

    /// <summary>Verifies GeoDistanceQuery exposes all coordinate and radius properties.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Properties Reflect Constructor Arguments")]
    public void GeoDistanceQuery_Properties_ReflectConstructorArguments()
    {
        var q = new GeoDistanceQuery("location", 51.5, -0.13, 5000.0);
        Assert.Equal("location", q.Field);
        Assert.Equal(51.5, q.CentreLat);
        Assert.Equal(-0.13, q.CentreLon);
        Assert.Equal(5000.0, q.RadiusMetres);
    }

    /// <summary>Verifies two identical GeoDistanceQuery instances are equal.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Equal Instances Are Equal")]
    public void GeoDistanceQuery_EqualInstances_AreEqual()
    {
        QueryIdentity.AssertEquality(
            static () => new GeoDistanceQuery("f", 51.5, -0.1, 1000.0),
            new GeoDistanceQuery("f", 51.5, -0.1, 1000.0) { Boost = 2f });
    }

    /// <summary>Verifies GeoDistanceQuery instances differ when radius differs.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Differ By Radius")]
    public void GeoDistanceQuery_DifferByRadius_NotEqual()
    {
        var a = new GeoDistanceQuery("f", 51.5, -0.1, 1000.0);
        var b = new GeoDistanceQuery("f", 51.5, -0.1, 2000.0);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies GeoDistanceQuery throws when field is null.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Null Field Throws")]
    public void GeoDistanceQuery_NullField_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new GeoDistanceQuery(null!, 51.5, -0.1, 1000.0));
    }

    /// <summary>Verifies GeoDistanceQuery instances differ when Field differs.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Differ By Field")]
    public void GeoDistanceQuery_DifferByField_NotEqual()
    {
        var a = new GeoDistanceQuery("location", 51.5, -0.1, 1000.0);
        var b = new GeoDistanceQuery("place", 51.5, -0.1, 1000.0);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies GeoDistanceQuery instances differ when CentreLat differs.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Differ By CentreLat")]
    public void GeoDistanceQuery_DifferByCentreLat_NotEqual()
    {
        var a = new GeoDistanceQuery("f", 51.5, -0.1, 1000.0);
        var b = new GeoDistanceQuery("f", 52.0, -0.1, 1000.0);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies GeoDistanceQuery instances differ when CentreLon differs.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Differ By CentreLon")]
    public void GeoDistanceQuery_DifferByCentreLon_NotEqual()
    {
        var a = new GeoDistanceQuery("f", 51.5, -0.1, 1000.0);
        var b = new GeoDistanceQuery("f", 51.5, 0.5, 1000.0);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies GeoDistanceQuery.Equals(object) returns false for null.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Equals Null Returns False")]
    public void GeoDistanceQuery_EqualsNull_ReturnsFalse()
    {
        var q = new GeoDistanceQuery("f", 51.5, -0.1, 1000.0);
        Assert.False(q.Equals((object?)null));
    }

    /// <summary>Verifies GeoDistanceQuery.Equals(object) returns false for a different type.</summary>
    [Fact(DisplayName = "GeoDistanceQuery: Equals Wrong Type Returns False")]
    public void GeoDistanceQuery_EqualsWrongType_ReturnsFalse()
    {
        var q = new GeoDistanceQuery("f", 51.5, -0.1, 1000.0);
        Assert.False(q.Equals("not a query"));
    }

    #endregion

    #region FunctionScoreQuery

    /// <summary>Verifies FunctionScoreQuery exposes Inner, NumericField, Mode, and Field.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Properties Reflect Constructor Arguments")]
    public void FunctionScoreQuery_Properties_ReflectConstructorArguments()
    {
        var inner = new TermQuery("body", "word");
        var q = new FunctionScoreQuery(inner, "score", ScoreMode.Multiply);
        Assert.Same(inner, q.Inner);
        Assert.Equal("score", q.NumericField);
        Assert.Equal(ScoreMode.Multiply, q.Mode);
        Assert.Equal("body", q.Field);
    }

    /// <summary>Verifies two identical FunctionScoreQuery instances are equal.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Equal Instances Are Equal")]
    public void FunctionScoreQuery_EqualInstances_AreEqual()
    {
        QueryIdentity.AssertEquality(
            static () => new FunctionScoreQuery(new TermQuery("f", "t"), "score"),
            new FunctionScoreQuery(new TermQuery("f", "u"), "score"),
            new FunctionScoreQuery(new TermQuery("f", "t"), "views"),
            new FunctionScoreQuery(new TermQuery("f", "t"), "score") { Boost = 2f });
    }

    /// <summary>Verifies FunctionScoreQuery instances differ when Mode differs.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Differ By Mode")]
    public void FunctionScoreQuery_DifferByMode_NotEqual()
    {
        var a = new FunctionScoreQuery(new TermQuery("f", "t"), "score", ScoreMode.Multiply);
        var b = new FunctionScoreQuery(new TermQuery("f", "t"), "score", ScoreMode.Replace);
        Assert.NotEqual(a, b);
    }

    /// <summary>Verifies FunctionScoreQuery throws when inner query is null.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Null Inner Throws")]
    public void FunctionScoreQuery_NullInner_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new FunctionScoreQuery(null!, "score"));
    }

    /// <summary>Verifies FunctionScoreQuery.Combine returns correct value for Multiply mode.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Combine Multiply")]
    public void FunctionScoreQuery_Combine_Multiply()
    {
        float result = FunctionScoreQuery.Combine(2.0f, 3.0, ScoreMode.Multiply);
        Assert.Equal(6.0f, result, precision: 5);
    }

    /// <summary>Verifies FunctionScoreQuery.Combine returns field value for Replace mode.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Combine Replace")]
    public void FunctionScoreQuery_Combine_Replace()
    {
        float result = FunctionScoreQuery.Combine(2.0f, 3.0, ScoreMode.Replace);
        Assert.Equal(3.0f, result, precision: 5);
    }

    /// <summary>Verifies FunctionScoreQuery.Combine sums scores for Sum mode.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Combine Sum")]
    public void FunctionScoreQuery_Combine_Sum()
    {
        float result = FunctionScoreQuery.Combine(2.0f, 3.0, ScoreMode.Sum);
        Assert.Equal(5.0f, result, precision: 5);
    }

    /// <summary>Verifies FunctionScoreQuery.Combine returns max score for Max mode.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Combine Max")]
    public void FunctionScoreQuery_Combine_Max()
    {
        float result = FunctionScoreQuery.Combine(2.0f, 5.0, ScoreMode.Max);
        Assert.Equal(5.0f, result, precision: 5);
    }

    /// <summary>Verifies FunctionScoreQuery.Combine returns query score for unknown mode.</summary>
    [Fact(DisplayName = "FunctionScoreQuery: Combine Default Falls Through")]
    public void FunctionScoreQuery_Combine_DefaultFallsThrough()
    {
        float result = FunctionScoreQuery.Combine(2.0f, 99.0, (ScoreMode)999);
        Assert.Equal(2.0f, result, precision: 5);
    }

    #endregion
}
