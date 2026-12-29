using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>
/// Contains unit tests for Search Analytics.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public sealed class SearchAnalyticsTests : IClassFixture<TestDirectoryFixture>
{
    private readonly string _path;

    public SearchAnalyticsTests(TestDirectoryFixture fixture) => _path = fixture.Path;

    /// <summary>
    /// Verifies the Search Events: Are Captured scenario.
    /// </summary>
    [Fact(DisplayName = "Search Events: Are Captured")]
    public void SearchEvents_AreCaptured()
    {
        // Arrange
        var dir = Path.Combine(_path, nameof(SearchEvents_AreCaptured));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        var analytics = new SearchAnalytics(capacity: 100);
        var config = new IndexSearcherConfig { SearchAnalytics = analytics };
        using var searcher = new IndexSearcher(mmap, config);

        // Act
        searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);
        searcher.Search(new TermQuery("body", "world"), 10, TestContext.Current.CancellationToken);

        // Assert
        var events = analytics.GetRecentEvents(10);
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("TermQuery", e.QueryType));
        Assert.All(events, static e =>
        {
            Assert.Equal(1, e.TotalHits);
            Assert.False(string.IsNullOrEmpty(e.Query));
            Assert.InRange(e.ElapsedMs, 0, 60_000);
            Assert.InRange(e.Timestamp, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow);
        });
    }

    /// <summary>
    /// Verifies the Ring Buffer: Drops Oldest When Full scenario.
    /// </summary>
    [Fact(DisplayName = "Ring Buffer: Drops Oldest When Full")]
    public void RingBuffer_DropsOldestWhenFull()
    {
        // Arrange
        var dir = Path.Combine(_path, nameof(RingBuffer_DropsOldestWhenFull));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        var analytics = new SearchAnalytics(capacity: 2);
        var config = new IndexSearcherConfig { SearchAnalytics = analytics };
        using var searcher = new IndexSearcher(mmap, config);

        // Act — perform 3 searches, only the latest 2 should be retained
        searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);
        searcher.Search(new TermQuery("body", "world"), 10, TestContext.Current.CancellationToken);
        searcher.Search(new TermQuery("body", "hello"), 5, TestContext.Current.CancellationToken);

        // Assert
        var events = analytics.GetRecentEvents(10);
        Assert.Equal([0, 1], events.Select(static e => e.TotalHits));
    }

    [Fact(DisplayName = "Recent Events: The latest ones, oldest first, and only once")]
    public void GetRecentEvents_ReturnsTheLatest()
    {
        var analytics = new SearchAnalytics(capacity: 5);
        for (int hits = 1; hits <= 7; hits++)
            analytics.Record(new MatchAllDocsQuery(), TimeSpan.FromMilliseconds(hits), hits, cacheHit: false);

        Assert.Equal([6, 7], analytics.GetRecentEvents(2).Select(static e => e.TotalHits));
        Assert.Empty(analytics.GetRecentEvents(0));
        analytics.Record(new MatchAllDocsQuery(), TimeSpan.Zero, 8, cacheHit: true);
        Assert.Equal([5, 8], analytics.GetRecentEvents(2).Select(static e => e.TotalHits));
        Assert.Equal([3, 4], analytics.DrainEvents().Select(static e => e.TotalHits));
        Assert.Empty(analytics.GetRecentEvents(10));
        Assert.Throws<ArgumentOutOfRangeException>("count", () => analytics.GetRecentEvents(-1));
    }

    /// <summary>
    /// Verifies the Export JSON: Produces Valid JSON Array scenario.
    /// </summary>
    [Fact(DisplayName = "Export JSON: Produces Valid JSON Array")]
    public void ExportJson_ProducesValidJsonArray()
    {
        // Arrange
        var dir = Path.Combine(_path, nameof(ExportJson_ProducesValidJsonArray));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "test"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        var analytics = new SearchAnalytics(capacity: 10);
        var config = new IndexSearcherConfig { SearchAnalytics = analytics };
        using var searcher = new IndexSearcher(mmap, config);

        searcher.Search(new TermQuery("body", "test"), 10, TestContext.Current.CancellationToken);

        // Act
        var sw = new StringWriter();
        analytics.ExportJson(sw);
        var json = sw.ToString();

        // Assert
        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        var exported = Assert.Single(parsed.RootElement.EnumerateArray());
        Assert.Contains("TermQuery", exported.EnumerateObject().Select(static property => property.Value.ToString()));
    }
}
