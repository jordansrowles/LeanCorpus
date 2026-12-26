using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>
/// Contains unit tests for Metrics.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public class MetricsTests : IDisposable
{
    private readonly string _dir;

    public MetricsTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "metrics_tests_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    /// <summary>
    /// Verifies the Default Metrics Collector: Records Search Latency scenario.
    /// </summary>
    [Fact(DisplayName = "Default Metrics Collector: Records Search Latency")]
    public void DefaultMetricsCollector_RecordsSearchLatency()
    {
        var metrics = new DefaultMetricsCollector();
        metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(15));
        metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(25));

        var snap = metrics.GetSnapshot();
        Assert.Equal(2, snap.SearchCount);
        Assert.Equal(40, snap.SearchTotalMs);
        Assert.Equal(25, snap.SearchMaxMs);
        Assert.Equal(20.0, snap.SearchAvgMs, 1);
    }

    /// <summary>
    /// Verifies the Default Metrics Collector: Records Cache Hit Miss scenario.
    /// </summary>
    [Fact(DisplayName = "Default Metrics Collector: Records Cache Hit Miss")]
    public void DefaultMetricsCollector_RecordsCacheHitMiss()
    {
        var metrics = new DefaultMetricsCollector();
        metrics.RecordCacheHit();
        metrics.RecordCacheHit();
        metrics.RecordCacheMiss();

        var snap = metrics.GetSnapshot();
        Assert.Equal(2, snap.CacheHits);
        Assert.Equal(1, snap.CacheMisses);
        Assert.Equal(2.0 / 3.0, snap.CacheHitRate, 10);
    }

    /// <summary>
    /// Verifies the Default Metrics Collector: Records Writer Ops scenario.
    /// </summary>
    [Fact(DisplayName = "Default Metrics Collector: Records Writer Ops")]
    public void DefaultMetricsCollector_RecordsWriterOps()
    {
        var metrics = new DefaultMetricsCollector();
        metrics.RecordFlush(TimeSpan.FromMilliseconds(50));
        metrics.RecordMerge(TimeSpan.FromMilliseconds(100), 3);
        metrics.RecordCommit(TimeSpan.FromMilliseconds(30));

        var snap = metrics.GetSnapshot();
        Assert.Equal(1, snap.FlushCount);
        Assert.Equal(50, snap.FlushTotalMs);
        Assert.Equal(1, snap.MergeCount);
        Assert.Equal(3, snap.MergeSegments);
        Assert.Equal(100, snap.MergeTotalMs);
        Assert.Equal(1, snap.CommitCount);
        Assert.Equal(30, snap.CommitTotalMs);
    }

    /// <summary>Verifies that durable synchronisation volume is observable.</summary>
    [Fact(DisplayName = "Default Metrics Collector: Records File Synchronisation")]
    public void DefaultMetricsCollector_RecordsFileSynchronisation()
    {
        var metrics = new DefaultMetricsCollector();

        metrics.RecordFileSync(TimeSpan.FromMilliseconds(12), 4096, 3);

        var snap = metrics.GetSnapshot();
        Assert.Equal(1, snap.FileSyncOperationCount);
        Assert.Equal(12, snap.FileSyncTotalMs);
        Assert.Equal(4096, snap.FileSyncBytes);
        Assert.Equal(3, snap.FileSyncFileCount);
    }

    /// <summary>
    /// Verifies the Latency Histogram: Distributes Samples scenario.
    /// </summary>
    [Fact(DisplayName = "Latency Histogram: Distributes Samples")]
    public void LatencyHistogram_DistributesSamples()
    {
        var metrics = new DefaultMetricsCollector();
        metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(0.5)); // bucket 0 (<1ms)
        metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(3));   // bucket 1 (<5ms)
        metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(7));   // bucket 2 (<10ms)
        metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(30));  // bucket 3 (<50ms)
        metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(2000));// bucket 7 (≥1000ms)

        var snap = metrics.GetSnapshot();
        Assert.NotNull(snap.LatencyHistogram);
        Assert.Equal([1, 1, 1, 1, 0, 0, 0, 1], snap.LatencyHistogram);

        // Every limit belongs to the bucket above it.
        foreach (int limit in new[] { 1, 5, 10, 50, 100, 500, 1000 })
            metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(limit));
        Assert.Equal([1, 2, 2, 2, 1, 1, 1, 2], metrics.GetSnapshot().LatencyHistogram);
    }

    /// <summary>
    /// Verifies the Null Metrics Collector: Is No-op scenario.
    /// </summary>
    [Fact(DisplayName = "Null Metrics Collector: Is No-op")]
    public void NullMetricsCollector_IsNoOp()
    {
        var metrics = NullMetricsCollector.Instance;
        metrics.RecordSearchLatency(TimeSpan.FromMilliseconds(10));
        metrics.RecordCacheHit();
        metrics.RecordCacheMiss();
        metrics.RecordFlush(TimeSpan.FromMilliseconds(10));
        metrics.RecordMerge(TimeSpan.FromMilliseconds(10), 2);
        metrics.RecordCommit(TimeSpan.FromMilliseconds(10));

        var snap = metrics.GetSnapshot();
        Assert.Same(MetricsSnapshot.Empty, snap);
        Assert.Equal((0L, 0L, 0L, 0L, 0L, 0L), (snap.SearchCount, snap.CacheHits, snap.CacheMisses, snap.FlushCount, snap.MergeCount, snap.CommitCount));
    }

    /// <summary>
    /// Verifies the Index Searcher: Records Metrics When Configured scenario.
    /// </summary>
    [Fact(DisplayName = "Index Searcher: Records Metrics When Configured")]
    public void IndexSearcher_RecordsMetrics_WhenConfigured()
    {
        var metrics = new TimeCollector();

        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world test metrics"));
        writer.AddDocument(doc);
        writer.Commit();
        writer.Dispose();

        var config = new IndexSearcherConfig { Metrics = metrics };
        using var searcher = new IndexSearcher(new MMapDirectory(_dir), config);

        var started = System.Diagnostics.Stopwatch.StartNew();
        searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);
        searcher.Search(new TermQuery("body", "world"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(2, metrics.Searches.Count);
        Assert.All(metrics.Searches, elapsed => Assert.InRange(elapsed, TimeSpan.FromTicks(1), started.Elapsed));
    }

    /// <summary>
    /// Verifies the Index Writer: Records Commit Metrics scenario.
    /// </summary>
    [Fact(DisplayName = "Index Writer: Records Commit Metrics")]
    public void IndexWriter_RecordsCommitMetrics()
    {
        var metrics = new TimeCollector();
        var config = new IndexWriterConfig { Metrics = metrics };

        using var writer = new IndexWriter(new MMapDirectory(_dir), config);
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "commit metrics test"));
        writer.AddDocument(doc);
        var started = System.Diagnostics.Stopwatch.StartNew();
        writer.Commit();

        Assert.InRange(Assert.Single(metrics.Commits), TimeSpan.FromTicks(1), started.Elapsed);
    }

    /// <summary>Keeps the times as they are, because a short one is zero whole milliseconds.</summary>
    private sealed class TimeCollector : IMetricsCollector
    {
        public List<TimeSpan> Searches { get; } = [];
        public List<TimeSpan> Commits { get; } = [];

        public void RecordSearchLatency(TimeSpan elapsed) => Searches.Add(elapsed);
        public void RecordCommit(TimeSpan elapsed) => Commits.Add(elapsed);
        public void RecordCacheHit() { }
        public void RecordCacheMiss() { }
        public void RecordFlush(TimeSpan elapsed) { }
        public void RecordMerge(TimeSpan elapsed, int segmentsMerged) { }
        public MetricsSnapshot GetSnapshot() => MetricsSnapshot.Empty;
    }
}
