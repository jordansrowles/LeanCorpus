using Rowles.LeanCorpus.Tests.Core.Fixtures;
using System.Reflection;
using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.XY;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Unit tests for the added query families and BM25F helper logic.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class QueryFamilyUnitTests
{
    [Fact(DisplayName = "MatchAllDocsQuery: Equal Instances Are Equal")]
    public void MatchAllDocsQuery_EqualInstances_AreEqual()
    {
        Assert.Equal(new MatchAllDocsQuery(), new MatchAllDocsQuery());
    }

    [Fact(DisplayName = "MatchNoDocsQuery: Exposes Reason And Empty Field")]
    public void MatchNoDocsQuery_Properties_ReflectConstructorArguments()
    {
        var query = new MatchNoDocsQuery("no eligible documents");

        Assert.Equal("no eligible documents", query.Reason);
        Assert.Equal(string.Empty, query.Field);
    }

    [Fact(DisplayName = "MatchNoDocsQuery: Equal Instances Have Same Hash")]
    public void MatchNoDocsQuery_EqualInstances_AreEqual()
    {
        var first = new MatchNoDocsQuery("filtered by policy");
        var second = new MatchNoDocsQuery("filtered by policy");

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact(DisplayName = "MatchNoDocsQuery: Different Reasons Are Not Equal")]
    public void MatchNoDocsQuery_DifferentReasons_AreNotEqual()
    {
        var first = new MatchNoDocsQuery("reason one");
        var second = new MatchNoDocsQuery("reason two");

        Assert.NotEqual(first, second);
    }

    [Fact(DisplayName = "MatchNoDocsQuery: Different Boosts Are Not Equal")]
    public void MatchNoDocsQuery_DifferentBoosts_AreNotEqual()
    {
        var first = new MatchNoDocsQuery("same reason") { Boost = 1.0f };
        var second = new MatchNoDocsQuery("same reason") { Boost = 2.0f };

        Assert.NotEqual(first, second);
    }

    [Fact(DisplayName = "MatchNoDocsQuery: Null And Different Type Are Not Equal")]
    public void MatchNoDocsQuery_NullAndDifferentType_AreNotEqual()
    {
        var query = new MatchNoDocsQuery();

        Assert.False(query.Equals((object?)null));
        Assert.False(query.Equals("not a query"));
    }

    [Fact(DisplayName = "TermInSetQuery: Normalises Term Order For Equality")]
    public void TermInSetQuery_NormalisesOrder_ForEquality()
    {
        var a = new TermInSetQuery("body", "beta", "alpha", "alpha");
        var b = new TermInSetQuery("body", "alpha", "beta");

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact(DisplayName = "TermInSetQuery: Qualified Term Cache Uses Volatile Publication")]
    public void TermInSetQuery_QualifiedTermCache_UsesVolatilePublication()
    {
        var field = typeof(TermInSetQuery).GetField("_cachedQualifiedTerms", BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(field);
        Assert.Contains(typeof(IsVolatile), field!.GetRequiredCustomModifiers());
    }

    [Fact(DisplayName = "PointInSetQuery: Normalises Point Order For Equality")]
    public void PointInSetQuery_NormalisesOrder_ForEquality()
    {
        var a = new PointInSetQuery("price", 20.0, 10.0, 10.0);
        var b = new PointInSetQuery("price", 10.0, 20.0);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact(DisplayName = "CombinedFieldsQuery: Normalises Fields Terms And Weights")]
    public void CombinedFieldsQuery_NormalisesFieldsTermsAndWeights()
    {
        var a = new CombinedFieldsQuery(
            ["body", "title"],
            ["beta", "alpha", "alpha"],
            fieldWeights: new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["title"] = 2.0f,
                ["body"] = 1.0f
            });

        var b = new CombinedFieldsQuery(
            ["title", "body"],
            ["alpha", "beta"],
            fieldWeights: new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["body"] = 1.0f,
                ["title"] = 2.0f
            });

        Assert.Equal(a, b);
        Assert.Equal(["body", "title"], a.Fields);
        Assert.Equal(["alpha", "beta"], a.Terms);
        Assert.Equal(["body", "title"], b.Fields);
        Assert.Equal(string.Empty, a.Field);
        Assert.Equal(2.0f, a.FieldWeights["title"]);
        Assert.Equal(1.0f, a.FieldWeights["body"]);
    }

    [Fact(DisplayName = "Query Families: Reject Empty Required Inputs")]
    public void QueryFamilies_RejectEmptyRequiredInputs()
    {
        Assert.Throws<ArgumentException>(() => new FieldExistsQuery(""));
        Assert.Throws<ArgumentNullException>(() => new MatchNoDocsQuery(null!));
        Assert.Throws<ArgumentException>(() => new TermInSetQuery("body", [""]));
        Assert.Throws<ArgumentException>(() => new TermInSetQuery("body", Array.Empty<string>()));
        Assert.Throws<ArgumentException>(() => new PointInSetQuery("price", Array.Empty<double>()));
        Assert.Throws<ArgumentException>(() => new MultiPhraseQuery("body", Array.Empty<string[]>()));
        Assert.Throws<ArgumentException>(() => new TermInSetQuery("", ["alpha"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PointInSetQuery("price", [double.NaN]));
        Assert.Throws<ArgumentException>(() => new PointInSetQuery("", [1.0]));
        Assert.Throws<ArgumentException>(() => new MultiPhraseQuery("body", [["alpha"], []]));
        Assert.Throws<ArgumentException>(() => new IntervalsTermSource("body", ""));
        Assert.Throws<ArgumentException>(() => new IntervalsPhraseSource("body", []));
        Assert.Throws<ArgumentException>(() => new IntervalsOrSource([]));
        Assert.Throws<ArgumentException>(() => new IntervalsOrderedSource(1, []));
        Assert.Throws<ArgumentException>(() => new IntervalsUnorderedSource(1, []));
        Assert.Throws<ArgumentException>(() => new CombinedFieldsQuery([""], ["alpha"]));
        Assert.Throws<ArgumentException>(() => new CombinedFieldsQuery(["body"], [""]));
        Assert.Throws<ArgumentException>(() => new CombinedFieldsQuery(
            ["body"],
            ["alpha"],
            fieldWeights: new Dictionary<string, float>(StringComparer.Ordinal) { ["title"] = 2.0f }));
    }

    [Fact(DisplayName = "BM25F Helper: Normalised Field Term Frequency Applies Weight")]
    public void Bm25FHelper_NormalisedFieldTermFrequency_AppliesWeight()
    {
        float unweighted = Bm25Scorer.NormaliseFieldTermFrequency(2f, 10, 10f);
        float weighted = Bm25Scorer.NormaliseFieldTermFrequency(2f, 10, 10f, 2f);

        Assert.Equal(unweighted * 2f, weighted, precision: 4);
    }

    [Fact(DisplayName = "BM25F Helper: Combined Score Uses Supplied Idf")]
    public void Bm25FHelper_CombinedScore_UsesSuppliedIdf()
    {
        float idf = Bm25Scorer.Idf(100, 5);
        float score = Bm25Scorer.ScoreCombinedWithIdf(idf, 3.5f);

        // k1 is 1.2.
        Assert.Equal(idf * (3.5f * 2.2f / 4.7f), score, 1e-5f);
        Assert.Equal(2 * score, Bm25Scorer.ScoreCombinedWithIdf(2 * idf, 3.5f), 1e-5f);
    }

    [Fact(DisplayName = "QueryCache: Vector query fingerprint includes retrieval options and filter")]
    public void QueryCache_VectorQueryFingerprint_IncludesRetrievalOptionsAndFilter()
    {
        var cache = new QueryCache(10);
        var original = new VectorQuery(
            "vector",
            [1f, 0f],
            topK: 3,
            efSearch: 24,
            oversamplingFactor: 2,
            filter: new TermQuery("kind", "a"));
        cache.Put(original, 10, TopDocs.Empty);

        var equivalent = new VectorQuery(
            "vector",
            [1f, 0f],
            topK: 3,
            efSearch: 24,
            oversamplingFactor: 2,
            filter: new TermQuery("kind", "a"));

        Assert.NotNull(cache.TryGet(equivalent, 10));
        Assert.Null(cache.TryGet(
            new VectorQuery("vector", [1f, 0f], 3, 25, 2, new TermQuery("kind", "a")), 10));
        Assert.Null(cache.TryGet(
            new VectorQuery("vector", [1f, 0f], 3, 24, 3, new TermQuery("kind", "a")), 10));
        Assert.Null(cache.TryGet(
            new VectorQuery("vector", [1f, 0f], 3, 24, 2, new TermQuery("kind", "b")), 10));
        Assert.Null(cache.TryGet(
            new VectorQuery("vector", [0f, 1f], 3, 24, 2, new TermQuery("kind", "a")), 10));
        Assert.Null(cache.TryGet(
            new VectorQuery("vector", [1f, 0f], 4, 24, 2, new TermQuery("kind", "a")), 10));
    }

    [Fact(DisplayName = "QueryCache: TermInSetQuery Fingerprint Is Order Invariant")]
    public void QueryCache_TermInSetQuery_Fingerprint_IsOrderInvariant()
    {
        int call = 0;
        QueryIdentity.AssertCached(() => call++ % 2 == 0 ? new TermInSetQuery("body", "beta", "alpha") : new TermInSetQuery("body", "alpha", "beta"),
            new TermInSetQuery("body", "alpha"), new TermInSetQuery("body", "alpha", "gamma"), new TermInSetQuery("title", "alpha", "beta"));
    }

    [Fact(DisplayName = "QueryCache: PointInSetQuery Fingerprint Is Order Invariant")]
    public void QueryCache_PointInSetQuery_Fingerprint_IsOrderInvariant()
    {
        int call = 0;
        QueryIdentity.AssertCached(() => call++ % 2 == 0 ? new PointInSetQuery("price", 2, 1) : new PointInSetQuery("price", 1, 2),
            new PointInSetQuery("price", 1), new PointInSetQuery("price", 1, 3), new PointInSetQuery("cost", 1, 2));
    }

    [Fact(DisplayName = "QueryCache: IntervalsQuery Fingerprint Matches Equivalent Source Tree")]
    public void QueryCache_IntervalsQuery_Fingerprint_MatchesEquivalentSourceTree()
    {
        QueryIdentity.AssertCached(static () => Containing(1, "alpha", "beta", "beta"),
            Containing(2, "alpha", "beta", "beta"), Containing(1, "beta", "alpha", "beta"), Containing(1, "alpha", "beta", "alpha"),
            new IntervalsQuery(new IntervalsOrderedSource(1, Term("alpha"), Term("beta"))),
            new IntervalsQuery(new IntervalsContainingSource(new IntervalsUnorderedSource(1, Term("alpha"), Term("beta")), Term("beta"))));

        static IntervalsQuery Containing(int gaps, string first, string second, string inside)
            => new(new IntervalsContainingSource(new IntervalsOrderedSource(gaps, Term(first), Term(second)), Term(inside)));
        static IntervalsTermSource Term(string term) => new("body", term);
    }

    [Fact(DisplayName = "Shape query equality and cache fingerprints include relation, geometry and boost")]
    public void ShapeQueries_UseValueEqualityAndDeterministicCacheIdentity()
    {
        Query[] others =
        [
            Shape("area", SpatialRelation.Intersects, 5, 2),
            Shape("area", SpatialRelation.Within, 4, 2),
            Shape("area", SpatialRelation.Intersects, 4, 3),
            Shape("place", SpatialRelation.Intersects, 4, 2),
        ];
        QueryIdentity.AssertEquality(static () => Shape("area", SpatialRelation.Intersects, 4, 2), others);
        QueryIdentity.AssertCached(static () => Shape("area", SpatialRelation.Intersects, 4, 2), others);

        static XYShapeQuery Shape(string field, SpatialRelation relation, float top, float boost)
            => new(field, relation, new XYRectangle(1, 2, 3, top)) { Boost = boost };
    }
}
