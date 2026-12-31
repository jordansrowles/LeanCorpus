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

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Two documents that differ only in the boost of their fields: every query must score the second one twice as high,
/// whatever the field type, also after a merge and in a sorted index.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class FieldBoostTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const float Boost = 2f;

    private static readonly Dictionary<string, Query> s_queries = new(StringComparer.Ordinal)
    {
        ["term"] = new TermQuery("text", "red"),
        ["must"] = Boolean(Occur.Must, new TermQuery("text", "red"), new TermQuery("text", "apple")),
        ["should"] = Boolean(Occur.Should, new TermQuery("text", "red"), new TermQuery("text", "apple")),
        ["must with a phrase"] = Boolean(Occur.Must, new PhraseQuery("text", "red", "apple"), new TermQuery("text", "pie")),
        ["must with a range"] = Boolean(Occur.Must, new RangeQuery("number", 0, 9)),
        ["phrase"] = new PhraseQuery("text", "red", "apple"),
        ["phrase of three"] = new PhraseQuery("text", "red", "apple", "pie"),
        ["multi phrase"] = new MultiPhraseQuery("text", [["red", "green"], ["apple"]]),
        ["prefix"] = new PrefixQuery("text", "app"),
        ["wildcard"] = new WildcardQuery("text", "a*le"),
        ["regular expression"] = new RegexpQuery("text", "app.e"),
        ["fuzzy"] = new FuzzyQuery("text", "appel", 2),
        ["terms in set"] = new TermInSetQuery("text", "red", "green"),
        ["term range"] = new TermRangeQuery("text", "a", "b"),
        ["synonym"] = new SynonymQuery("text", "red", "apple"),
        ["span term"] = new SpanTermQuery("text", "red"),
        ["span near"] = new SpanNearQuery([new SpanTermQuery("text", "red"), new SpanTermQuery("text", "apple")], 1),
        ["exists"] = new FieldExistsQuery("text"),
        ["string"] = new TermQuery("string", "one"),
        ["string prefix"] = new PrefixQuery("string", "o"),
        ["number range"] = new RangeQuery("number", 0, 9),
        ["number set"] = new PointInSetQuery("number", 5),
        ["long range"] = new Int64RangeQuery("long", 0, 9),
        ["long set"] = new Int64PointInSetQuery("long", 5L),
        ["vector"] = new VectorQuery("vector", [1, 2], 10),
        ["geo distance"] = new GeoDistanceQuery("place", 1, 1, 1000),
        ["geo box"] = new GeoBoundingBoxQuery("place", 0, 2, 0, 2),
        ["xy distance"] = new XYDistanceQuery("point", new XYPoint(1, 1), 5),
        ["xy box"] = new XYBoundingBoxQuery("point", new XYRectangle(0, 0, 5, 5)),
        ["xy shape"] = new XYShapeQuery("shape", SpatialRelation.Intersects, new XYRectangle(0, 0, 5, 5)),
        ["geo shape"] = new GeoShapeQuery("area", SpatialRelation.Intersects, new GeoRectangle(0, 0, 5, 5)),
    };

    [Theory(DisplayName = "Field Boost: Every query applies the boost of every field type")]
    [InlineData("one segment")]
    [InlineData("merged")]
    [InlineData("sorted")]
    public void EveryQuery_AppliesTheBoost(string layout)
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        var config = new IndexWriterConfig();
        if (layout == "sorted")
            config.IndexSort = new IndexSort(new SortField(SortFieldType.String, "id", descending: true));
        using (var writer = new IndexWriter(directory, config))
        {
            writer.AddDocument(Document("plain", 1f));
            if (layout == "merged")
                writer.Commit();
            writer.AddDocument(Document("twice", Boost));
            writer.Commit();
            if (layout == "merged")
                writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Single(searcher.GetSegmentReaders());
        var ratios = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, query) in s_queries)
        {
            Dictionary<string, float> scores = searcher.Search(query, 10, TestContext.Current.CancellationToken).ScoreDocs
                .ToDictionary(hit => searcher.GetStoredFields(hit.DocId)["id"][0], static hit => hit.Score);
            Assert.True(scores.Count == 2, $"{name} found {scores.Count} documents.");
            ratios[name] = (scores["twice"] / scores["plain"]).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
        Assert.All(ratios, static ratio => Assert.Equal((ratio.Key, "2"), (ratio.Key, ratio.Value)));
    }

    private static BooleanQuery Boolean(Occur occur, params Query[] queries)
    {
        var builder = new BooleanQuery.Builder();
        foreach (Query query in queries)
            builder.Add(query, occur);
        return builder.Build();
    }

    private static LeanDocument Document(string id, float boost)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new TextField("text", "red apple pie", stored: false, boost: boost));
        document.Add(new StringField("string", "one", stored: true, boost: boost));
        document.Add(new NumericField("number", 5, stored: true, boost: boost));
        document.Add(new Int64Field("long", 5, stored: true, boost: boost));
        document.Add(new VectorField("vector", new float[] { 1, 2 }, boost));
        document.Add(new GeoPointField("place", 1, 1, boost));
        document.Add(new XYPointField("point", 1, 1, boost));
        document.Add(new XYShapeField("shape", new XYRectangle(1, 1, 2, 2), boost));
        document.Add(new LatLonShapeField("area", new GeoRectangle(1, 1, 2, 2), boost));
        return document;
    }
}
