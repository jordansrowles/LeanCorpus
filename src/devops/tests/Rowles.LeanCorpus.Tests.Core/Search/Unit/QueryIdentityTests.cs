using System.Net;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Search.Spatial;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Queries that can return different results must never share a result cache entry. Each case lists one query type
/// with one variant for every setting, so a setting missing from the cache key or from equality fails here.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class QueryIdentityTests
{
    private static readonly Dictionary<Type, Func<Query>[]> s_cases = new()
    {
        [typeof(TermQuery)] = [() => new TermQuery("f", "a"), () => new TermQuery("g", "a"), () => new TermQuery("f", "b")],
        [typeof(PhraseQuery)] =
        [
            () => new PhraseQuery("f", 1, "a", "b"), () => new PhraseQuery("g", 1, "a", "b"),
            () => new PhraseQuery("f", 2, "a", "b"), () => new PhraseQuery("f", 1, "b", "a"),
            () => new PhraseQuery("f", ["a", "b"], [0, 2], 1),
        ],
        [typeof(MultiPhraseQuery)] =
        [
            () => new MultiPhraseQuery("f", [["a", "b"], ["c"]], [0, 1], 1),
            () => new MultiPhraseQuery("g", [["a", "b"], ["c"]], [0, 1], 1),
            () => new MultiPhraseQuery("f", [["a"], ["b", "c"]], [0, 1], 1),
            () => new MultiPhraseQuery("f", [["a", "b"], ["c"]], [0, 2], 1),
            () => new MultiPhraseQuery("f", [["a", "b"], ["c"]], [0, 1], 2),
        ],
        [typeof(BooleanQuery)] =
        [
            () => Bool(1, (Term("a"), Occur.Should), (Term("b"), Occur.Should)),
            () => Bool(2, (Term("a"), Occur.Should), (Term("b"), Occur.Should)),
            () => Bool(1, (Term("a"), Occur.Should), (Term("c"), Occur.Should)),
            () => Bool(1, (Term("a"), Occur.Should), (Term("b"), Occur.MustNot)),
            () => Bool(1, (Term("a"), Occur.Should), (Term("b"), Occur.Must)),
        ],
        [typeof(DrillDownQuery)] =
        [
            () => new DrillDownQuery(Term("a"), new DrillDownSelection("d", "x")),
            () => new DrillDownQuery(Term("b"), new DrillDownSelection("d", "x")),
            () => new DrillDownQuery(Term("a"), new DrillDownSelection("e", "x")),
            () => new DrillDownQuery(Term("a"), new DrillDownSelection("d", "y")),
        ],
        [typeof(ConstantScoreQuery)] =
        [
            () => new ConstantScoreQuery(Term("a"), 2f), () => new ConstantScoreQuery(Term("b"), 2f),
            () => new ConstantScoreQuery(Term("a"), 3f),
        ],
        [typeof(DisjunctionMaxQuery)] = [() => DisMax(0.1f, "a", "b"), () => DisMax(0.2f, "a", "b"), () => DisMax(0.1f, "a", "c")],
        [typeof(RrfQuery)] = [() => Rrf(60, "a", "b"), () => Rrf(10, "a", "b"), () => Rrf(60, "a", "c")],
        [typeof(BlockJoinQuery)] = [() => new BlockJoinQuery(Term("a")), () => new BlockJoinQuery(Term("b"))],
        [typeof(FunctionScoreQuery)] =
        [
            () => new FunctionScoreQuery(Term("a"), "rank", ScoreMode.Multiply),
            () => new FunctionScoreQuery(Term("b"), "rank", ScoreMode.Multiply),
            () => new FunctionScoreQuery(Term("a"), "price", ScoreMode.Multiply),
            () => new FunctionScoreQuery(Term("a"), "rank", ScoreMode.Sum),
        ],
        [typeof(FunctionQuery)] =
        [
            () => new FunctionQuery(DoubleValuesSource.FromDoubleField("rank")),
            () => new FunctionQuery(DoubleValuesSource.FromDoubleField("price")),
            () => new FunctionQuery(DoubleValuesSource.FromInt64Field("rank")),
            () => new FunctionQuery(DoubleValuesSource.Constant(1)),
            () => new FunctionQuery(DoubleValuesSource.Constant(2)),
        ],
        [typeof(CombinedFieldsQuery)] =
        [
            () => new CombinedFieldsQuery(["f", "g"], ["a", "b"], 1, Weights(1f)),
            () => new CombinedFieldsQuery(["f", "h"], ["a", "b"], 1, Weights(1f)),
            () => new CombinedFieldsQuery(["f", "g"], ["a", "c"], 1, Weights(1f)),
            () => new CombinedFieldsQuery(["f", "g"], ["a", "b"], 2, Weights(1f)),
            () => new CombinedFieldsQuery(["f", "g"], ["a", "b"], 1, Weights(3f)),
            () => new CombinedFieldsQuery(["f", "g"], ["h"], 1, Weights(1f)),
            () => new CombinedFieldsQuery(["f"], ["g", "h"], 1, Weights(1f)),
        ],
        [typeof(VectorQuery)] =
        [
            () => new VectorQuery("v", [1f, 0f], 5, 50, 2, Term("a")), () => new VectorQuery("w", [1f, 0f], 5, 50, 2, Term("a")),
            () => new VectorQuery("v", [1f, 1f], 5, 50, 2, Term("a")), () => new VectorQuery("v", [1f, 0f], 6, 50, 2, Term("a")),
            () => new VectorQuery("v", [1f, 0f], 5, 60, 2, Term("a")), () => new VectorQuery("v", [1f, 0f], 5, 50, 3, Term("a")),
            () => new VectorQuery("v", [1f, 0f], 5, 50, 2, Term("b")), () => new VectorQuery("v", [1f, 0f], 5, 50, 2),
        ],
        [typeof(MoreLikeThisQuery)] =
        [
            () => Like(1, new()), () => Like(2, new()), () => new MoreLikeThisQuery(1, ["f"], new()),
            () => Like(1, new() { MinTermFreq = 2 }), () => Like(1, new() { MinDocFreq = 2 }),
            () => Like(1, new() { MaxDocFreq = 9 }), () => Like(1, new() { MaxQueryTerms = 3 }),
            () => Like(1, new() { MinWordLength = 5 }), () => Like(1, new() { BoostByScore = false }),
        ],
        [typeof(PrefixQuery)] =
        [
            () => new PrefixQuery("f", "a", 5), () => new PrefixQuery("g", "a", 5),
            () => new PrefixQuery("f", "b", 5), () => new PrefixQuery("f", "a", 6), () => new PrefixQuery("f", "a"),
        ],
        [typeof(WildcardQuery)] =
        [
            () => new WildcardQuery("f", "a*", 5), () => new WildcardQuery("g", "a*", 5),
            () => new WildcardQuery("f", "a?", 5), () => new WildcardQuery("f", "a*", 6), () => new WildcardQuery("f", "a*"),
        ],
        [typeof(RegexpQuery)] =
        [
            () => new RegexpQuery("f", "a.", RegexOptions.None, 5), () => new RegexpQuery("g", "a.", RegexOptions.None, 5),
            () => new RegexpQuery("f", "b.", RegexOptions.None, 5), () => new RegexpQuery("f", "a.", RegexOptions.IgnoreCase, 5),
            () => new RegexpQuery("f", "a.", RegexOptions.None, 6),
        ],
        [typeof(FuzzyQuery)] =
        [
            () => new FuzzyQuery("f", "word", 2, 5), () => new FuzzyQuery("g", "word", 2, 5),
            () => new FuzzyQuery("f", "ward", 2, 5), () => new FuzzyQuery("f", "word", 1, 5), () => new FuzzyQuery("f", "word", 2, 6),
        ],
        [typeof(TermRangeQuery)] =
            Range((f, lo, hi, incLo, incHi) => new TermRangeQuery(f, lo ? "a" : "b", hi ? "y" : "z", incLo, incHi)),
        [typeof(RangeQuery)] =
            Range((f, lo, hi, incLo, incHi) => new RangeQuery(f, lo ? 1 : 2, hi ? 8 : 9, incLo, incHi)),
        [typeof(Int64RangeQuery)] =
            Range((f, lo, hi, incLo, incHi) => new Int64RangeQuery(f, lo ? 1 : 2, hi ? 8 : 9, incLo, incHi)),
        [typeof(Int32RangeQuery)] =
            Range((f, lo, hi, incLo, incHi) => new Int32RangeQuery(f, lo ? 1 : 2, hi ? 8 : 9, incLo, incHi)),
        [typeof(SingleRangeQuery)] =
            Range((f, lo, hi, incLo, incHi) => new SingleRangeQuery(f, lo ? 1 : 2, hi ? 8 : 9, incLo, incHi)),
        [typeof(BinaryRangeQuery)] =
            Range((f, lo, hi, incLo, incHi) => new BinaryRangeQuery(f, Bytes(lo ? 1 : 2), Bytes(hi ? 8 : 9), incLo, incHi)),
        [typeof(InetAddressRangeQuery)] =
            Range((f, lo, hi, incLo, incHi) => new InetAddressRangeQuery(f, Address(lo ? 1 : 2), Address(hi ? 8 : 9), incLo, incHi)),
        [typeof(PointInSetQuery)] =
            [() => new PointInSetQuery("f", 1d, 2d), () => new PointInSetQuery("g", 1d, 2d), () => new PointInSetQuery("f", 1d, 3d)],
        [typeof(Int64PointInSetQuery)] =
            [() => new Int64PointInSetQuery("f", 1L, 2L), () => new Int64PointInSetQuery("g", 1L, 2L), () => new Int64PointInSetQuery("f", 1L, 3L)],
        [typeof(Int32PointInSetQuery)] =
            [() => new Int32PointInSetQuery("f", 1, 2), () => new Int32PointInSetQuery("g", 1, 2), () => new Int32PointInSetQuery("f", 1, 3)],
        [typeof(SinglePointInSetQuery)] =
            [() => new SinglePointInSetQuery("f", 1f, 2f), () => new SinglePointInSetQuery("g", 1f, 2f), () => new SinglePointInSetQuery("f", 1f, 3f)],
        [typeof(BinaryPointInSetQuery)] =
        [
            () => new BinaryPointInSetQuery("f", new byte[] { 1 }, new byte[] { 2 }),
            () => new BinaryPointInSetQuery("g", new byte[] { 1 }, new byte[] { 2 }),
            () => new BinaryPointInSetQuery("f", new byte[] { 1 }, new byte[] { 3 }),
        ],
        [typeof(InetAddressPointInSetQuery)] =
        [
            () => new InetAddressPointInSetQuery("f", Address(1), Address(2)),
            () => new InetAddressPointInSetQuery("g", Address(1), Address(2)),
            () => new InetAddressPointInSetQuery("f", Address(1), Address(3)),
        ],
        [typeof(TermInSetQuery)] =
            [() => new TermInSetQuery("f", "a", "b"), () => new TermInSetQuery("g", "a", "b"), () => new TermInSetQuery("f", "a", "c")],
        [typeof(TermsQuery)] =
            [() => new TermsQuery("f", Bytes(1), Bytes(2)), () => new TermsQuery("g", Bytes(1), Bytes(2)), () => new TermsQuery("f", Bytes(1), Bytes(3))],
        [typeof(SynonymQuery)] =
            [() => new SynonymQuery("f", "a", "b"), () => new SynonymQuery("g", "a", "b"), () => new SynonymQuery("f", "a", "c")],
        [typeof(FieldExistsQuery)] = [() => new FieldExistsQuery("f"), () => new FieldExistsQuery("g")],
        [typeof(MatchAllDocsQuery)] = [() => new MatchAllDocsQuery()],
        [typeof(MatchNoDocsQuery)] = [() => new MatchNoDocsQuery("one"), () => new MatchNoDocsQuery("two")],
        [typeof(IntervalsQuery)] =
        [
            () => Intervals(new IntervalsTermSource("f", "a")), () => Intervals(new IntervalsTermSource("f", "b")),
            () => Intervals(new IntervalsTermSource("g", "a")), () => Intervals(new IntervalsPhraseSource("f", "a", "b")),
            () => Intervals(new IntervalsPhraseSource("f", "a", "c")), () => Intervals(new IntervalsOrSource(Source("a"), Source("b"))),
            () => Intervals(new IntervalsOrSource(Source("a"), Source("c"))),
            () => Intervals(new IntervalsOrderedSource(1, Source("a"), Source("b"))),
            () => Intervals(new IntervalsOrderedSource(2, Source("a"), Source("b"))),
            () => Intervals(new IntervalsOrderedSource(1, Source("a"), Source("c"))),
            () => Intervals(new IntervalsUnorderedSource(1, Source("a"), Source("b"))),
            () => Intervals(new IntervalsUnorderedSource(2, Source("a"), Source("b"))),
            () => Intervals(new IntervalsUnorderedSource(1, Source("a"), Source("c"))),
            () => Intervals(new IntervalsContainingSource(Source("a"), Source("b"))),
            () => Intervals(new IntervalsContainingSource(Source("b"), Source("a"))),
            () => Intervals(new IntervalsContainedBySource(Source("a"), Source("b"))),
            () => Intervals(new IntervalsContainedBySource(Source("b"), Source("a"))),
            () => Intervals(new IntervalsNotContainingSource(Source("a"), Source("b"))),
            () => Intervals(new IntervalsNotContainingSource(Source("b"), Source("a"))),
        ],
        [typeof(SpanTermQuery)] = [() => Span("a"), () => Span("b"), () => new SpanTermQuery("g", "a")],
        [typeof(SpanNearQuery)] =
        [
            () => new SpanNearQuery([Span("a"), Span("b")], 1), () => new SpanNearQuery([Span("a"), Span("c")], 1),
            () => new SpanNearQuery([Span("a"), Span("b")], 2), () => new SpanNearQuery([Span("a"), Span("b")], 1, inOrder: false),
        ],
        [typeof(SpanOrQuery)] = [() => new SpanOrQuery(Span("a"), Span("b")), () => new SpanOrQuery(Span("a"), Span("c"))],
        [typeof(SpanNotQuery)] =
        [
            () => new SpanNotQuery(Span("a"), Span("b")), () => new SpanNotQuery(Span("c"), Span("b")),
            () => new SpanNotQuery(Span("a"), Span("c")),
        ],
        [typeof(SpanFirstQuery)] =
            [() => new SpanFirstQuery(Span("a"), 1), () => new SpanFirstQuery(Span("b"), 1), () => new SpanFirstQuery(Span("a"), 2)],
        [typeof(SpanWithinQuery)] =
        [
            () => new SpanWithinQuery(Span("a"), Span("b")), () => new SpanWithinQuery(Span("c"), Span("b")),
            () => new SpanWithinQuery(Span("a"), Span("c")),
        ],
        [typeof(SpanContainingQuery)] =
        [
            () => new SpanContainingQuery(Span("a"), Span("b")), () => new SpanContainingQuery(Span("c"), Span("b")),
            () => new SpanContainingQuery(Span("a"), Span("c")),
        ],
        [typeof(FieldMaskingSpanQuery)] =
        [
            () => new FieldMaskingSpanQuery(Span("a"), "m"), () => new FieldMaskingSpanQuery(Span("b"), "m"),
            () => new FieldMaskingSpanQuery(Span("a"), "n"),
        ],
        [typeof(SpanMultiTermQueryWrapper)] =
        [
            () => new SpanMultiTermQueryWrapper(new PrefixQuery("f", "a")), () => new SpanMultiTermQueryWrapper(new PrefixQuery("f", "b")),
            () => new SpanMultiTermQueryWrapper(new WildcardQuery("f", "a*")),
        ],
        [typeof(GeoDistanceQuery)] =
        [
            () => new GeoDistanceQuery("f", 1, 2, 3), () => new GeoDistanceQuery("g", 1, 2, 3), () => new GeoDistanceQuery("f", 9, 2, 3),
            () => new GeoDistanceQuery("f", 1, 9, 3), () => new GeoDistanceQuery("f", 1, 2, 9),
        ],
        [typeof(GeoBoundingBoxQuery)] =
        [
            () => new GeoBoundingBoxQuery("f", 1, 5, 2, 6), () => new GeoBoundingBoxQuery("g", 1, 5, 2, 6),
            () => new GeoBoundingBoxQuery("f", 0, 5, 2, 6), () => new GeoBoundingBoxQuery("f", 1, 7, 2, 6),
            () => new GeoBoundingBoxQuery("f", 1, 5, 0, 6), () => new GeoBoundingBoxQuery("f", 1, 5, 2, 7),
        ],
        [typeof(GeoShapeQuery)] =
        [
            () => new GeoShapeQuery("f", SpatialRelation.Within, new GeoRectangle(1, 2, 5, 6)),
            () => new GeoShapeQuery("g", SpatialRelation.Within, new GeoRectangle(1, 2, 5, 6)),
            () => new GeoShapeQuery("f", SpatialRelation.Contains, new GeoRectangle(1, 2, 5, 6)),
            () => new GeoShapeQuery("f", SpatialRelation.Within, new GeoRectangle(1, 2, 5, 7)),
            () => new GeoShapeQuery("f", SpatialRelation.Within, new GeoPoint(1, 2)),
            () => new GeoShapeQuery("f", SpatialRelation.Within, new GeoPoint(1, 3)),
            () => new GeoShapeQuery("f", SpatialRelation.Within, Polygon(5)),
            () => new GeoShapeQuery("f", SpatialRelation.Within, Polygon(6)),
        ],
        [typeof(XYDistanceQuery)] =
        [
            () => new XYDistanceQuery("f", new XYPoint(1, 2), 3), () => new XYDistanceQuery("g", new XYPoint(1, 2), 3),
            () => new XYDistanceQuery("f", new XYPoint(1, 9), 3), () => new XYDistanceQuery("f", new XYPoint(1, 2), 9),
        ],
        [typeof(XYBoundingBoxQuery)] =
        [
            () => new XYBoundingBoxQuery("f", new XYRectangle(1, 2, 5, 6)), () => new XYBoundingBoxQuery("g", new XYRectangle(1, 2, 5, 6)),
            () => new XYBoundingBoxQuery("f", new XYRectangle(1, 2, 5, 7)),
        ],
        [typeof(XYShapeQuery)] =
        [
            () => new XYShapeQuery("f", SpatialRelation.Within, new XYRectangle(1, 2, 5, 6)),
            () => new XYShapeQuery("g", SpatialRelation.Within, new XYRectangle(1, 2, 5, 6)),
            () => new XYShapeQuery("f", SpatialRelation.Contains, new XYRectangle(1, 2, 5, 6)),
            () => new XYShapeQuery("f", SpatialRelation.Within, new XYRectangle(1, 2, 5, 7)),
            () => new XYShapeQuery("f", SpatialRelation.Within, new XYCircle(1, 2, 3)),
            () => new XYShapeQuery("f", SpatialRelation.Within, new XYCircle(1, 2, 4)),
        ],
    };

    public static TheoryData<string> QueryTypes => [.. s_cases.Keys.Select(static type => type.Name)];

    [Theory(DisplayName = "Query identity: Every setting separates cached results")]
    [MemberData(nameof(QueryTypes))]
    public void EverySetting_SeparatesCachedResults(string typeName)
    {
        Func<Query>[] variants = Variants(typeName);

        for (int i = 0; i < variants.Length; i++)
        {
            var cache = new QueryCache(50);
            cache.Put(variants[i](), 10, TopDocs.Empty);

            for (int j = 0; j < variants.Length; j++)
            {
                bool hit = cache.TryGet(variants[j](), 10) is not null;
                Assert.True(hit == (i == j), $"{typeName}: looking up variant {j} after storing variant {i} gave hit={hit}.");
            }
        }
    }

    [Theory(DisplayName = "Query identity: Every setting takes part in equality")]
    [MemberData(nameof(QueryTypes))]
    public void EverySetting_TakesPartInEquality(string typeName)
    {
        Func<Query>[] variants = Variants(typeName);

        for (int i = 0; i < variants.Length; i++)
        {
            Assert.Equal(variants[i]().GetHashCode(), variants[i]().GetHashCode());
            for (int j = 0; j < variants.Length; j++)
            {
                bool equal = variants[i]().Equals(variants[j]());
                Assert.True(equal == (i == j), $"{typeName}: variants {i} and {j} gave equal={equal}.");
            }
        }
    }

    [Fact(DisplayName = "Query identity: Every public query type has a case")]
    public void EveryPublicQueryType_HasACase()
    {
        string[] missing = [.. typeof(Query).Assembly.GetExportedTypes()
            .Where(static type => !type.IsAbstract && type.IsSubclassOf(typeof(Query)) && !s_cases.ContainsKey(type))
            .Select(static type => type.Name)];

        Assert.Empty(missing);
    }

    // Boost is a setting of every query, so it is appended as a last variant here rather than in each case.
    private static Func<Query>[] Variants(string typeName)
    {
        Func<Query>[] variants = s_cases.Single(pair => pair.Key.Name == typeName).Value;
        return [.. variants, () => { Query query = variants[0](); query.Boost = 7f; return query; }];
    }

    private static Func<Query>[] Range(Func<string, bool, bool, bool, bool, Query> create) =>
    [
        () => create("f", true, true, true, true), () => create("g", true, true, true, true),
        () => create("f", false, true, true, true), () => create("f", true, false, true, true),
        () => create("f", true, true, false, true), () => create("f", true, true, true, false),
    ];

    private static TermQuery Term(string term) => new("f", term);
    private static SpanTermQuery Span(string term) => new("f", term);
    private static IntervalsTermSource Source(string term) => new("f", term);
    private static IntervalsQuery Intervals(IntervalsSource source) => new(source);
    private static MoreLikeThisQuery Like(int docId, MoreLikeThisParameters parameters) => new(docId, ["f", "g"], parameters);
    private static ReadOnlyMemory<byte> Bytes(int value) => new[] { (byte)value };
    private static IPAddress Address(int last) => new([10, 0, 0, (byte)last]);
    private static Dictionary<string, float> Weights(float weight) => new() { ["f"] = weight };
    private static GeoPolygon Polygon(double north) => new([new(1, 1), new(1, 4), new(north, 4), new(north, 1)]);

    private static BooleanQuery Bool(int minimumShouldMatch, params (Query Query, Occur Occur)[] clauses)
    {
        var builder = new BooleanQuery.Builder().SetMinimumNumberShouldMatch(minimumShouldMatch);
        foreach (var (query, occur) in clauses)
            builder.Add(query, occur);
        return builder.Build();
    }

    private static DisjunctionMaxQuery DisMax(float tieBreaker, params string[] terms)
    {
        var builder = new DisjunctionMaxQuery.Builder().WithTieBreakerMultiplier(tieBreaker);
        foreach (string term in terms)
            builder.Add(Term(term));
        return builder.Build();
    }

    private static RrfQuery Rrf(int k, params string[] terms)
    {
        var query = new RrfQuery(k);
        foreach (string term in terms)
            query.Add(Term(term));
        return query;
    }

    [Fact(DisplayName = "Query cache: Different queries with the same hash code do not share a result")]
    public void SameHashCode_DoesNotShareAResult()
    {
        var cache = new QueryCache();
        var result = new TopDocs(1, [new ScoreDoc(3, 1f)]);
        cache.Put(new CollidingQuery("first"), 10, result);
        cache.Put(Wrap("first"), 10, result);

        Assert.Equal(result.ScoreDocs, cache.TryGet(new CollidingQuery("first"), 10)?.ScoreDocs);
        Assert.Equal(result.ScoreDocs, cache.TryGet(Wrap("first"), 10)?.ScoreDocs);
        Assert.Null(cache.TryGet(new CollidingQuery("second"), 10));
        Assert.Null(cache.TryGet(Wrap("second"), 10));

        static Query Wrap(string value) => new ConstantScoreQuery(new CollidingQuery(value), 2f);
    }

    private sealed class CollidingQuery(string value) : Query
    {
        private readonly string _value = value;

        public override string Field => "body";

        public override bool Equals(object? obj) => obj is CollidingQuery other && other._value == _value;

        public override int GetHashCode() => 1;
    }
}
