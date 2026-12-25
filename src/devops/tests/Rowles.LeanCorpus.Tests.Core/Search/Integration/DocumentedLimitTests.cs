using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Limits that the architecture decisions promise: what is just allowed, and what is refused.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class DocumentedLimitTests : IDisposable
{
    private const int MaximumVertices = 100_000;
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "limits-");
    public DocumentedLimitTests() => Directory.CreateDirectory(_path);
    public void Dispose() => Directory.Delete(_path, true);

    [Theory(DisplayName = "Rewriting: A query may rewrite itself 15 times, and an endless one is refused")]
    [InlineData(1, true)]
    [InlineData(15, true)]
    [InlineData(16, false)]
    [InlineData(int.MaxValue, false)]
    public void RewriteRounds_AreLimited(int rounds, bool allowed)
    {
        using var directory = new MMapDirectory(_path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(Words("alpha beta"));
        writer.AddDocument(Words("beta"));
        writer.Commit();
        using var searcher = new IndexSearcher(directory);
        var alone = new CountdownQuery(rounds, new TermQuery("body", "alpha"));
        var nested = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "beta"), Occur.Must)
            .Add(alone, Occur.Must)
            .Build();

        foreach (Query query in new Query[] { alone, nested })
        {
            if (allowed)
                Assert.Equal([0], searcher.Search(query, 10).ScoreDocs.Select(static hit => hit.DocId));
            else
                Assert.Contains("did not stabilise", Assert.Throws<InvalidOperationException>(() => searcher.Search(query, 10)).Message);
        }
    }

    [Fact(DisplayName = "Indexing: A token that spans several positions is refused unless it is flattened")]
    public void TokenGraph_IsRefusedUnlessFlattened()
    {
        var synonyms = new SynonymMap();
        synonyms.Add("united kingdom", ["uk"]);
        using (var directory = new MMapDirectory(_path))
        {
            using var writer = new IndexWriter(directory, new IndexWriterConfig
            {
                DefaultAnalyser = new Analyser(new Tokeniser(), new SynonymGraphFilter(synonyms)),
            });
            Assert.Contains("FlattenGraphFilter", Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Words("visit united kingdom today"))).Message);
        }

        string flattened = Path.Combine(_path, "flattened");
        Directory.CreateDirectory(flattened);
        using var second = new MMapDirectory(flattened);
        using (var writer = new IndexWriter(second, new IndexWriterConfig
        {
            DefaultAnalyser = new Analyser(new Tokeniser(), new SynonymGraphFilter(synonyms), new FlattenGraphFilter()),
        }))
        {
            writer.AddDocument(Words("visit united kingdom today"));
            writer.Commit();
        }
        using var searcher = new IndexSearcher(second);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "kingdom"), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "uk"), 10).TotalHits);
    }

    [Fact(DisplayName = "Shapes: A value may have 100,000 vertices and parts together, and no more")]
    public void ShapeVertices_AreLimited()
    {
        static GeoLineString GeoLine(int points) => new(Enumerable.Range(0, points).Select(static i => new GeoPoint(i % 2, i * 0.001)));
        static XYLineString XYLine(int points) => new(Enumerable.Range(0, points).Select(static i => new XYPoint(i, i % 2)));

        _ = new LatLonShapeField("shape", GeoLine(MaximumVertices));
        _ = new XYShapeField("shape", XYLine(MaximumVertices));
        Assert.Throws<ArgumentException>(() => new LatLonShapeField("shape", GeoLine(MaximumVertices + 1)));
        Assert.Throws<ArgumentException>(() => new XYShapeField("shape", XYLine(MaximumVertices + 1)));

        // Each part of a collection counts once itself, as well as its vertices.
        _ = new LatLonShapeField("shape", new GeoGeometryCollection([GeoLine(MaximumVertices - 3), new GeoPoint(1, 1)]));
        _ = new XYShapeField("shape", new XYGeometryCollection([XYLine(MaximumVertices - 3), new XYPoint(1, 1)]));
        Assert.Throws<ArgumentException>(() => new LatLonShapeField("shape", new GeoGeometryCollection([GeoLine(MaximumVertices - 2), new GeoPoint(1, 1)])));
        Assert.Throws<ArgumentException>(() => new XYShapeField("shape", new XYGeometryCollection([XYLine(MaximumVertices - 2), new XYPoint(1, 1)])));
        Assert.Throws<ArgumentException>(() => new LatLonShapeField("shape", new GeoGeometryCollection(Enumerable.Repeat<IGeoGeometry>(new GeoPoint(1, 1), MaximumVertices + 1))));
        Assert.Throws<ArgumentException>(() => new XYShapeField("shape", new XYGeometryCollection(Enumerable.Repeat<IXYGeometry>(new XYPoint(1, 1), MaximumVertices + 1))));
    }

    private static LeanDocument Words(string text)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", text));
        return document;
    }

    /// <summary>Becomes another query a given number of times before it becomes the target.</summary>
    private sealed class CountdownQuery(int rounds, Query target) : Query
    {
        private readonly int _rounds = rounds;
        private readonly Query _target = target;

        public override string Field => _target.Field;
        public override Query Rewrite() => _rounds == 1 ? _target : new CountdownQuery(_rounds - 1, _target);
        public override bool Equals(object? obj) => obj is CountdownQuery other && other._rounds == _rounds && other._target.Equals(_target);
        public override int GetHashCode() => HashCode.Combine(_rounds, _target);
    }
}
