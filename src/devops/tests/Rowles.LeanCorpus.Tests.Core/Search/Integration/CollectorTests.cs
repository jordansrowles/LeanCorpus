using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Tests for <see cref="IndexSearcher.Count"/> and <see cref="IndexSearcher.Search(Query, ICollector)"/>.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class CollectorTests : IDisposable
{
    private readonly string _dir;

    public CollectorTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "lc_collector_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    [Fact(DisplayName = "TopNCollector: Zero Capacity Retains Total Hits")]
    public void TopNCollector_ZeroCapacityRetainsTotalHits()
    {
        var collector = new TopNCollector(0);
        for (int i = 0; i < 17; i++) collector.Collect(i, i);
        TopDocs results = collector.ToTopDocs();
        Assert.Equal(17, results.TotalHits);
        Assert.Empty(results.ScoreDocs);
    }

    [Fact(DisplayName = "Count: Returns correct count for TermQuery")]
    public void Count_TermQuery_ReturnsCorrectCount()
    {
        var dir = new MMapDirectory(_dir);
        using (var w = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 100; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", i % 2 == 0 ? "even" : "odd"));
                w.AddDocument(doc);
            }
            w.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());
        Assert.Equal(50, searcher.Count(new TermQuery("body", "even")));
        Assert.Equal(50, searcher.Count(new TermQuery("body", "odd")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrefixQuery_CountsAllSegmentsAndOrdersEqualScoresByDocumentId(bool parallel)
    {
        using var directory = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(directory,
            new IndexWriterConfig { MaxBufferedDocs = 1, MergePolicy = NoMergePolicy.Instance }))
        {
            writer.AddDocument(Doc("match"));
            writer.AddDocument(Doc("other"));
            writer.AddDocument(Doc("match"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig
        {
            ParallelSearch = parallel,
            MaxConcurrency = 2,
            EnableQueryCache = false
        });
        Assert.Equal(3, searcher.GetSegmentReaders().Count);
        var query = new PrefixQuery("body", "mat");
        Assert.Equal(2, searcher.Count(query));
        var results = searcher.Search(query, 2);
        Assert.Equal(2, results.TotalHits);
        Assert.Equal([0, 2], results.ScoreDocs.Select(static hit => hit.DocId));
    }

    [Fact(DisplayName = "Count: MatchAllDocsQuery returns total doc count")]
    public void Count_MatchAllDocsQuery_ReturnsTotalDocCount()
    {
        var dir = new MMapDirectory(_dir);
        using (var w = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 42; i++)
                w.AddDocument(Doc($"doc {i}"));
            w.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());
        Assert.Equal(42, searcher.Count(new MatchAllDocsQuery()));
    }

    [Fact(DisplayName = "Count: BooleanQuery returns correct count")]
    public void Count_BooleanQuery_ReturnsCorrectCount()
    {
        var dir = new MMapDirectory(_dir);
        using (var w = new IndexWriter(dir, new IndexWriterConfig()))
        {
            var d1 = new LeanDocument();
            d1.Add(new TextField("body", "alpha beta"));
            w.AddDocument(d1);

            var d2 = new LeanDocument();
            d2.Add(new TextField("body", "alpha gamma"));
            w.AddDocument(d2);

            var d3 = new LeanDocument();
            d3.Add(new TextField("body", "beta gamma"));
            w.AddDocument(d3);

            w.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());
        var bq = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "alpha"), Occur.Must)
            .Add(new TermQuery("body", "beta"), Occur.Must)
            .Build();
        Assert.Equal(1, searcher.Count(bq));
    }

    [Fact(DisplayName = "Count: Empty index returns zero")]
    public void Count_EmptyIndex_ReturnsZero()
    {
        var dir = new MMapDirectory(_dir);
        using var w = new IndexWriter(dir, new IndexWriterConfig());
        w.Commit();

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());
        Assert.Equal(0, searcher.Count(new TermQuery("body", "nothing")));
        Assert.Equal(0, searcher.Count(new MatchAllDocsQuery()));
    }

    [Fact(DisplayName = "Count: Matches Search TotalHits")]
    public void Count_MatchesSearchTotalHits()
    {
        var dir = new MMapDirectory(_dir);
        using (var w = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 200; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"document number {i}"));
                doc.Add(new NumericField("val", i));
                w.AddDocument(doc);
            }
            w.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());

        // Count via Count() should match TotalHits from Search().
        int count = searcher.Count(new TermQuery("body", "document"));
        int totalHits = searcher.Search(new TermQuery("body", "document"), 10, TestContext.Current.CancellationToken).TotalHits;
        Assert.Equal(200, totalHits);
        Assert.Equal(200, count);

        // Same for range query.
        int rangeCount = searcher.Count(new RangeQuery("val", 0.0, 99.0));
        int rangeHits = searcher.Search(new RangeQuery("val", 0.0, 99.0), 10, TestContext.Current.CancellationToken).TotalHits;
        Assert.Equal(100, rangeHits);
        Assert.Equal(100, rangeCount);
    }

    [Fact(DisplayName = "Search(ICollector): Custom collector receives all hits")]
    public void Search_Collector_ReceivesAllHits()
    {
        var dir = new MMapDirectory(_dir);
        using (var w = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 50; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", "match"));
                w.AddDocument(doc);
            }
            w.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());
        var collector = new TrackingCollector();
        searcher.Search(new TermQuery("body", "match"), collector);
        Assert.Equal(50, collector.TotalHits);
        Assert.Equal(50, collector.DocIds.Count);
        Assert.All(collector.Scores, score => Assert.True(score > 0, $"Expected positive score, got {score}"));
        Assert.Equal(Enumerable.Range(0, 50), collector.DocIds);
    }

    [Fact(DisplayName = "Search(ICollector): CountCollector matches Count()")]
    public void Search_Collector_CountCollectorMatchesCount()
    {
        var dir = new MMapDirectory(_dir);
        using (var w = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 75; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", i % 3 == 0 ? "target" : "other"));
                w.AddDocument(doc);
            }
            w.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());

        // CountCollector is a struct; hold as ICollector so the box is updated in-place.
        ICollector cc = new CountCollector();
        searcher.Search(new TermQuery("body", "target"), cc);
        Assert.Equal(25, ((CountCollector)cc).TotalHits);
        Assert.Equal(25, searcher.Count(new TermQuery("body", "target")));
    }

    [Fact(DisplayName = "Search(ICollector): BooleanQuery through collector")]
    public void Search_Collector_BooleanQuery()
    {
        var dir = new MMapDirectory(_dir);
        using (var w = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 20; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", i % 3 == 0 ? $"other {i}" : $"item {i}"));
                doc.Add(new NumericField("price", i));
                w.AddDocument(doc);
            }
            w.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());

        var bq = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "item"), Occur.Must)
            .Add(new RangeQuery("price", 5.0, 15.0), Occur.Must)
            .Build();

        var collector = new TrackingCollector();
        searcher.Search(bq, collector);
        // 5 to 15, without the multiples of three.
        Assert.Equal([5, 7, 8, 10, 11, 13, 14], collector.DocIds);
    }

    [Fact(DisplayName = "Search(ICollector): Custom collector receives more than 1024 hits")]
    public void Search_Collector_ReceivesMoreThan1024Hits()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 0; i < 1_100; i++)
                writer.AddDocument(Doc("match"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());
        var collector = new TrackingCollector();

        searcher.Search(new TermQuery("body", "match"), collector);

        Assert.Equal(1_100, collector.TotalHits);
        Assert.Equal(Enumerable.Range(0, 1_100), collector.DocIds);
    }

    [Fact(DisplayName = "Search(ILeafCollector): Receives segment and scorer callbacks")]
    public void Search_LeafCollector_ReceivesSegmentAndScorerCallbacks()
    {
        var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(
            dir,
            new IndexWriterConfig { MaxBufferedDocs = 1, MergePolicy = NoMergePolicy.Instance }))
        {
            writer.AddDocument(Doc("match"));
            writer.AddDocument(Doc("match"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(dir, new IndexSearcherConfig());
        var collector = new TrackingLeafCollector();

        searcher.Search(new TermQuery("body", "match"), collector);

        Assert.Equal(2, collector.TotalHits);
        Assert.Equal(2, collector.Segments.Count);
        Assert.All(collector.ScoredDocs, item => Assert.True(item.Score > 0));
        Assert.Equal([(0, 0, 1), (1, 1, 1)], collector.Segments);
        Assert.Equal([0, 1], collector.ScoredDocs.Select(static item => item.DocId));
    }

    private static LeanDocument Doc(string body)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("body", body));
        return doc;
    }

    /// <summary>Collector that records every doc ID and score for assertions.</summary>
    private sealed class TrackingCollector : ICollector
    {
        public int TotalHits { get; private set; }
        public List<int> DocIds { get; } = [];
        public List<float> Scores { get; } = [];

        public void Collect(int docId, float score)
        {
            TotalHits++;
            DocIds.Add(docId);
            Scores.Add(score);
        }
    }

    private sealed class TrackingLeafCollector : ILeafCollector
    {
        private Scorer? _scorer;

        public int TotalHits { get; private set; }
        public List<(int Ordinal, int DocBase, int MaxDoc)> Segments { get; } = [];
        public List<(int DocId, float Score)> ScoredDocs { get; } = [];

        public void SetSegment(int ordinal, int docBase, int maxDoc)
            => Segments.Add((ordinal, docBase, maxDoc));

        public void SetScorer(Scorer scorer) => _scorer = scorer;

        public void Collect(int docId, float score)
        {
            Assert.NotNull(_scorer);
            Assert.Equal(docId, _scorer.DocId);
            Assert.Equal(score, _scorer.Score());
            TotalHits++;
            ScoredDocs.Add((docId, score));
        }
    }
}
