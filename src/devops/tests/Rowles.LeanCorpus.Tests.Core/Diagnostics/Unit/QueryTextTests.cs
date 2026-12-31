using System.Net;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>Checks that query text is recorded only when asked for, and how each query is written.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public sealed class QueryTextTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly (Query Query, string Text)[] s_queries =
    [
        (new TermQuery("body", "york"), "body:york"),
        (new TermQuery("body", "york") { Boost = 2.5f }, "body:york^2.5"),
        (new PrefixQuery("body", "yor"), "body:yor*"),
        (new WildcardQuery("body", "y?rk*"), "body:y?rk*"),
        (new FuzzyQuery("body", "yrok", 1), "body:yrok~1"),
        (new RegexpQuery("body", "yo[rk]+"), "body:/yo[rk]+/"),
        (new PhraseQuery("title", "red", "apple"), "title:\"red apple\""),
        (new PhraseQuery("title", 2, "red", "apple"), "title:\"red apple\"~2"),
        (new MultiPhraseQuery("title", [["red", "green"], ["apple"]], [0, 1], 1), "title:\"(green OR red) (apple)\"~1"),
        (new SynonymQuery("body", "car", "auto"), "body:(auto OR car)"),
        (new TermInSetQuery("id", ["a1", "b2"]), "id:(a1 OR b2)"),
        (new TermsQuery("id", Encoding.UTF8.GetBytes("é1")), "id:(é1)"),
        (new CombinedFieldsQuery(["title", "body"], ["york"]), "(body title):(york)"),
        (new TermRangeQuery("name", "adam", "eve", true, false), "name:[adam TO eve}"),
        (new TermRangeQuery("name", null, "eve", true, true), "name:[* TO eve]"),
        (new RangeQuery("price", 1.5, 20, true, false), "price:[1.5 TO 20}"),
        (new SingleRangeQuery("price", 1.5f, 20f, false, true), "price:{1.5 TO 20]"),
        (new Int32RangeQuery("year", 1990, 2026, true, true), "year:[1990 TO 2026]"),
        (new Int64RangeQuery("size", -1, 5_000_000_000, true, true), "size:[-1 TO 5000000000]"),
        (new InetAddressRangeQuery("ip", IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.9"), true, true), "ip:[10.0.0.1 TO 10.0.0.9]"),
        (new BinaryRangeQuery("key", new byte[] { 1 }, null, true, true), "key:[0x01 TO *]"),
        (new PointInSetQuery("price", [1.5, 2]), "price:(1.5 OR 2)"),
        (new SinglePointInSetQuery("price", [1.5f]), "price:(1.5)"),
        (new Int32PointInSetQuery("year", [1990, 2026]), "year:(1990 OR 2026)"),
        (new Int64PointInSetQuery("size", [7]), "size:(7)"),
        (new InetAddressPointInSetQuery("ip", [IPAddress.Parse("10.0.0.1")]), "ip:(10.0.0.1)"),
        (new BinaryPointInSetQuery("key", [new byte[] { 0xAB, 1 }]), "key:(0xAB01)"),
        (new FieldExistsQuery("isbn"), "isbn:*"),
        (new MatchAllDocsQuery(), "*:*"),
        (new MatchNoDocsQuery("test"), "nothing"),
        (new MoreLikeThisQuery(7, ["body"]), "like(document 7)"),
        (new VectorQuery("embedding", [1f, 2f, 3f], 5), "embedding:vector(3 dimensions, top 5)"),
        (new VectorQuery("embedding", [1f, 2f, 3f], 5, filter: new TermQuery("town", "york")), "embedding:vector(3 dimensions, top 5) filter(town:york)"),
        (new ConstantScoreQuery(new TermQuery("body", "york")), "constant(body:york)"),
        (new DisjunctionMaxQuery().Add(new TermQuery("title", "york")).Add(new TermQuery("body", "york")), "max(title:york, body:york)"),
        (new RrfQuery().Add(new TermQuery("body", "york")).Add(new VectorQuery("embedding", [1f], 5)), "rrf(body:york, embedding:vector(1 dimensions, top 5))"),
        (new DrillDownQuery(new TermQuery("body", "york"), new DrillDownSelection("colour", "red"), new DrillDownSelection("place", new FacetPath("uk", "york"))), "body:york facet colour:red facet place:uk / york"),
        (new FunctionQuery(DoubleValuesSource.Scores), "function()"),
        (new GeoShapeQuery("place", SpatialRelation.Intersects, new GeoRectangle(50, -2, 54, 1)), "place:intersects(GeoRectangle)"),
        (new IntervalsQuery(new IntervalsPhraseSource("body", "red", "apple")), "body:\"red apple\""),
        (new IntervalsQuery(new IntervalsOrSource(new IntervalsTermSource("body", "red"), new IntervalsTermSource("body", "apple"))), "or(body:red, body:apple)"),
        (new IntervalsQuery(new IntervalsOrderedSource(2, new IntervalsTermSource("body", "red"), new IntervalsTermSource("body", "apple"))), "ordered(body:red, body:apple)~2"),
        (new IntervalsQuery(new IntervalsUnorderedSource(0, new IntervalsTermSource("body", "red"), new IntervalsTermSource("body", "apple"))), "near(body:red, body:apple)"),
        (new IntervalsQuery(new IntervalsContainingSource(new IntervalsTermSource("body", "red"), new IntervalsTermSource("body", "apple"))), "containing(body:red, body:apple)"),
        (new IntervalsQuery(new IntervalsContainedBySource(new IntervalsTermSource("body", "red"), new IntervalsTermSource("body", "apple"))), "within(body:red, body:apple)"),
        (new IntervalsQuery(new IntervalsNotContainingSource(new IntervalsTermSource("body", "red"), new IntervalsTermSource("body", "apple"))), "notcontaining(body:red, body:apple)"),
        (new BlockJoinQuery(new TermQuery("size", "xl")), "children(size:xl)"),
        (new FunctionScoreQuery(new TermQuery("body", "york"), "rating"), "function(body:york)"),
        (new GeoBoundingBoxQuery("place", 50, 54.5, -2, 1), "place:box(50, -2, 54.5, 1)"),
        (new GeoDistanceQuery("place", 53.96, -1.08, 500), "place:circle(53.96, -1.08, 500 m)"),
        (new XYBoundingBoxQuery("spot", new XYRectangle(1, 2, 3, 4)), "spot:box(1, 2, 3, 4)"),
        (new XYDistanceQuery("spot", new XYPoint(1, 2), 3), "spot:circle(1, 2, 3)"),
        (new XYShapeQuery("area", SpatialRelation.Within, new XYRectangle(1, 2, 3, 4)), "area:within(XYRectangle)"),
        (new SpanTermQuery("body", "red"), "body:red"),
        (new SpanNearQuery([new SpanTermQuery("body", "red"), new SpanTermQuery("body", "apple")], 3, true), "ordered(body:red, body:apple)~3"),
        (new SpanOrQuery([new SpanTermQuery("body", "red"), new SpanTermQuery("body", "green")]), "or(body:red, body:green)"),
        (new SpanNotQuery(new SpanTermQuery("body", "red"), new SpanTermQuery("body", "green")), "not(body:red, body:green)"),
        (new SpanFirstQuery(new SpanTermQuery("body", "red"), 4), "first(body:red)~4"),
        (new SpanContainingQuery(new SpanTermQuery("body", "red"), new SpanTermQuery("body", "green")), "containing(body:red, body:green)"),
        (new SpanWithinQuery(new SpanTermQuery("body", "red"), new SpanTermQuery("body", "green")), "within(body:red, body:green)"),
        (new SpanMultiTermQueryWrapper(new PrefixQuery("body", "re")), "span(body:re*)"),
        (new FieldMaskingSpanQuery(new SpanTermQuery("body", "red"), "title"), "title as(body:red)"),
    ];

    [Fact(DisplayName = "Query text: every query is written in a readable form")]
    public void Describe_EveryQuery()
    {
        foreach (var (query, text) in s_queries)
            Assert.Equal(text, QueryText.Describe(query));

        var boolean = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "run"), Occur.Must)
            .Add(new PhraseQuery("title", 2, "red", "apple"), Occur.MustNot)
            .Add(new BooleanQuery.Builder().Add(new TermQuery("a", "1"), Occur.Should).Add(new TermQuery("b", "2"), Occur.Should).Build(), Occur.Must)
            .Build();
        Assert.Equal("+body:run -title:\"red apple\"~2 +(a:1 b:2)", QueryText.Describe(boolean));
    }

    [Fact(DisplayName = "Query text: no built-in query is left out")]
    public void Describe_KnowsEveryBuiltInQuery()
    {
        IEnumerable<string> known = s_queries.Select(static query => query.Query.GetType()).Append(typeof(BooleanQuery)).Distinct().Select(static type => type.Name).Order();

        Assert.Equal(typeof(Query).Assembly.GetExportedTypes().Where(static type => type.IsSubclassOf(typeof(Query)) && !type.IsAbstract).Select(static type => type.Name).Order(), known);
    }

    [Fact(DisplayName = "Query text: a long query is cut")]
    public void Describe_LongQuery_IsCut()
    {
        Query deep = new TermQuery("body", "york");
        for (int i = 0; i < 100_000; i++)
            deep = new ConstantScoreQuery(deep);
        Query[] queries =
        [
            new TermInSetQuery("id", Enumerable.Range(0, 50_000).Select(static id => $"number{id}")),
            new TermQuery("body", new string('x', 50_000)),
            new TermQuery("b", string.Concat(Enumerable.Repeat("😀", 5000))),
            new TermQuery("bo", string.Concat(Enumerable.Repeat("😀", 5000))),
            deep,
        ];

        foreach (Query query in queries)
        {
            string text = QueryText.Describe(query);
            Assert.InRange(text.Length, QueryText.MaximumLength - 1, QueryText.MaximumLength);
            Assert.EndsWith("...", text);
            Assert.False(char.IsHighSurrogate(text[^4]));
        }
    }

    [Theory(DisplayName = "Query text: recorded only when it is turned on")]
    [InlineData(false)]
    [InlineData(true)]
    public void Text_IsRecordedOnlyWhenTurnedOn(bool include)
    {
        string path = Path.Combine(fixture.Path, $"{nameof(Text_IsRecordedOnlyWhenTurnedOn)}_{include}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "Jane Smith of York"));
            writer.AddDocument(document);
            writer.Commit();
        }

        var output = new StringWriter();
        var analytics = new SearchAnalytics { IncludeQueryText = include };
        using (var log = new SlowQueryLog(0, output) { IncludeQueryText = include })
        using (var searcher = new IndexSearcher(directory, new IndexSearcherConfig { SlowQueryLog = log, SearchAnalytics = analytics }))
        {
            Assert.Equal(1, searcher.Search(new TermQuery("body", "smith"), 10, TestContext.Current.CancellationToken).TotalHits);
        }

        string[] logged = [.. output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => JsonDocument.Parse(line).RootElement.GetProperty("Query").GetString()!)];
        string[] recorded = [.. analytics.GetRecentEvents(10).Select(static item => item.Query)];
        string expected = include ? "body:smith" : typeof(TermQuery).FullName!;
        Assert.Equal([expected], logged);
        Assert.Equal([expected], recorded);
    }

    [Fact(DisplayName = "Query text: a custom query gives its own text only when it is turned on")]
    public void CustomQuery_GivesItsOwnText()
    {
        Assert.Equal("people named smith", QueryText.For(new NamedQuery("smith"), includeText: true));
        Assert.Equal(typeof(NamedQuery).ToString(), QueryText.For(new NamedQuery("smith"), includeText: false));
    }

    /// <summary>A custom query whose own text holds what was searched for.</summary>
    private sealed class NamedQuery(string name) : Query
    {
        public override string Field => "body";

        public override bool Equals(object? obj) => obj is NamedQuery other && other.ToString() == ToString();

        public override int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);

        public override string ToString() => $"people named {name}";
    }
}
