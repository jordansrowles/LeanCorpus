using System.Collections.Concurrent;
using System.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>
/// Verifies that <see cref="LeanCorpusActivitySource"/> emits activities with the expected names
/// and tags for Search, Commit, Flush, and Merge operations.
/// </summary>
/// <remarks>
/// Each test scopes its captures to a per-test parent activity. The listener captures every
/// activity from the production source, but the assertions only consider activities whose
/// <see cref="Activity.RootId"/> matches the test's parent. This isolates the assertions from
/// any other test in the suite that emits activities from the same source in parallel.
/// </remarks>
[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public sealed class ActivitySourceTests : IDisposable
{
    private const string SourceName = "Rowles.LeanCorpus";
    private const string TestSourceName = "Rowles.LeanCorpus.Tests.ActivityScope";

    private readonly string _dir;
    private readonly ConcurrentBag<Activity> _captured = [];
    private readonly ActivityListener _listener;
    private readonly ActivitySource _testSource = new(TestSourceName);

    public ActivitySourceTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "activity_tests_");
        Directory.CreateDirectory(_dir);

        _listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == SourceName || src.Name == TestSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => _captured.Add(a)
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose()
    {
        _listener.Dispose();
        _testSource.Dispose();
        foreach (var a in _captured) a.Dispose();
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    /// <summary>
    /// Starts a parent activity used as the scoping anchor for the test. Production activities
    /// started while this is current become children, sharing <see cref="Activity.RootId"/>.
    /// </summary>
    private Activity StartScope([System.Runtime.CompilerServices.CallerMemberName] string name = "")
        => _testSource.StartActivity(name) ?? throw new InvalidOperationException("Test scope activity could not be started.");

    private IEnumerable<Activity> Scoped(Activity scope)
        => _captured.Where(a => a.RootId == scope.RootId && a.Source.Name == SourceName);

    /// <summary>Verifies terminal filesystem failures retain actionable operation details.</summary>
    [Fact(DisplayName = "Diagnostics: Filesystem Failure Includes Operation Details")]
    public void FileSystemFailure_IncludesOperationDetails()
    {
        using var scope = StartScope();
        var exception = new IOException("sharing violation", unchecked((int)0x80070020));

        LeanCorpusActivitySource.TraceFileSystemFailure(
            exception,
            "file.move",
            @"C:\index\segments.tmp",
            @"C:\index\segments_1",
            retryCount: 3,
            elapsed: TimeSpan.FromMilliseconds(625));

        var failure = Assert.Single(scope.Events, static item => item.Name == "filesystem.operation.failed");
        var tags = failure.Tags.ToDictionary(static item => item.Key, static item => item.Value);
        Assert.Equal("file.move", tags["filesystem.operation"]);
        Assert.Equal(@"C:\index\segments.tmp", tags["filesystem.path"]);
        Assert.Equal(@"C:\index\segments_1", tags["filesystem.destination_path"]);
        Assert.Equal(exception.HResult, tags["exception.hresult"]);
        Assert.Equal(3, tags["filesystem.retry_count"]);
        Assert.Equal(625d, tags["filesystem.elapsed_ms"]);
    }

    /// <summary>
    /// Verifies the Search: Emits Activity With Query Type Tag scenario.
    /// </summary>
    [Fact(DisplayName = "Search: Emits Activity With Query Type Tag")]
    public void Search_EmitsActivity_WithQueryTypeTag()
    {
        using var scope = StartScope();
        using var writer = CreateAndPopulateIndex();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        searcher.Search(new TermQuery("body", "hello"), 5, TestContext.Current.CancellationToken);

        var activity = Scoped(scope).FirstOrDefault(a => a.OperationName == "leancorpus.search");
        Assert.NotNull(activity);
        Assert.Equal("TermQuery", activity!.GetTagItem("search.query_type"));
    }

    /// <summary>
    /// Verifies the Search: Emits Activity With Total Hits Tag scenario.
    /// </summary>
    [Fact(DisplayName = "Search: Emits Activity With Total Hits Tag")]
    public void Search_EmitsActivity_WithTotalHitsTag()
    {
        using var scope = StartScope();
        using var writer = CreateAndPopulateIndex();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);

        var activity = Scoped(scope).FirstOrDefault(a => a.OperationName == "leancorpus.search");
        Assert.NotNull(activity);
        Assert.NotNull(activity!.GetTagItem("search.total_hits"));
    }

    /// <summary>
    /// Verifies the Commit: Emits Activity With Segment Count Tag scenario.
    /// </summary>
    [Fact(DisplayName = "Commit: Emits Activity With Segment Count Tag")]
    public void Commit_EmitsActivity_WithSegmentCountTag()
    {
        using var scope = StartScope();
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "commit activity test"));
        writer.AddDocument(doc);
        writer.Commit();
        writer.AddDocument(doc);
        writer.Commit();
        writer.Dispose();

        var commits = Scoped(scope).Where(a => a.OperationName == "leancorpus.index.commit").OrderBy(static a => a.StartTimeUtc);
        Assert.Equal([1, 2], commits.Select(static a => a.GetTagItem("index.segment_count")));
    }

    /// <summary>
    /// Verifies the Flush: Emits Activity With Doc Count Tag scenario.
    /// </summary>
    [Fact(DisplayName = "Flush: Emits Activity With Doc Count Tag")]
    public void Flush_EmitsActivity_WithDocCountTag()
    {
        using var scope = StartScope();
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "flush activity test"));
        writer.AddDocument(doc);
        writer.Commit();
        writer.Dispose();

        var activity = Scoped(scope).FirstOrDefault(a => a.OperationName == "leancorpus.index.flush");
        Assert.NotNull(activity);
        Assert.NotNull(activity.GetTagItem("index.doc_count"));
    }

    /// <summary>Verifies a forced merge emits the merge span and records the merge metrics.</summary>
    [Fact(DisplayName = "Merge: Emits Activity And Records Merge Metrics")]
    public void Merge_EmitsActivity_AndRecordsMergeMetrics()
    {
        using var scope = StartScope();
        var metrics = new DefaultMetricsCollector();
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Metrics = metrics }))
        {
            for (int i = 0; i < 2; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"merge activity test {i}"));
                writer.AddDocument(doc);
                writer.Commit();
            }
            writer.ForceMerge(1);
        }

        var activity = Assert.Single(Scoped(scope), static a => a.OperationName == "leancorpus.index.merge");
        Assert.Equal(2, activity.GetTagItem("index.segments_merged"));
        Assert.Equal(2, activity.GetTagItem("index.doc_count"));
        Assert.Equal(true, activity.GetTagItem("index.merge.succeeded"));
        Assert.NotNull(activity.GetTagItem("index.segment_id"));
        var snapshot = metrics.GetSnapshot();
        Assert.Equal((1L, 2L), (snapshot.MergeCount, snapshot.MergeSegments));
        Assert.InRange(snapshot.MergeTotalMs, 0, (long)scope.Duration.TotalMilliseconds + 60_000);
    }

    /// <summary>
    /// Verifies the Activities: Have Correct Source Name scenario.
    /// </summary>
    [Fact(DisplayName = "Activities: Have Correct Source Name")]
    public void Activities_HaveCorrectSourceName()
    {
        // Listens to every source of LeanCorpus, so an activity from another one would be seen.
        var all = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name.StartsWith("Rowles", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = all.Add
        };
        ActivitySource.AddActivityListener(listener);
        using var scope = StartScope();
        using var writer = CreateAndPopulateIndex();
        writer.Dispose();

        var snapshot = all.Where(a => a.RootId == scope.RootId && a != scope
            && !a.OperationName.StartsWith("leancorpus.store.", StringComparison.Ordinal)).ToList();
        Assert.Contains(snapshot, static a => a.OperationName == "leancorpus.index.commit");
        Assert.Contains(snapshot, static a => a.OperationName == "leancorpus.index.flush");
        Assert.NotEmpty(snapshot);
        Assert.All(snapshot, a =>
        {
            Assert.Equal(SourceName, a.Source.Name);
            Assert.Equal(string.Empty, a.Source.Version);
        });
    }

    private IndexWriter CreateAndPopulateIndex()
    {
        var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc);
        writer.Commit();
        return writer;
    }
}

/// <summary>
/// Verifies that the production source emits nothing once no listener is attached. It runs outside
/// the parallel collections: a parallel test's listener or in-flight stop callback would otherwise
/// make the check depend on timing.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ActivityListenerProcessStateCollection
{
    public const string Name = "Activity listener process state";
}

[Collection(ActivityListenerProcessStateCollection.Name)]
[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public sealed class ActivitySourceNoListenerTests
{
    [Fact(DisplayName = "Disposed listener: receives no more activities")]
    public void DisposedListener_ReceivesNoMoreActivities()
    {
        // Other tests write at the same time, so only activities started under this one count.
        using var root = new Activity("test").Start();
        var captured = new ConcurrentBag<Activity>();
        var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Rowles.LeanCorpus",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == root.TraceId)
                    captured.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);

        var path = RepositoryTemporaryStorage.NewPath("tests", "act_nolisten_");
        Directory.CreateDirectory(path);
        try
        {
            using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig());
            WriteAndCommit(writer);
            int before = captured.Count;
            Assert.True(before > 0, "The listener received nothing while it was attached.");

            listener.Dispose();
            WriteAndCommit(writer);
            Assert.Equal(before, captured.Count);
        }
        finally
        {
            listener.Dispose();
            TestDirectoryFixture.TryDeleteDirectory(path);
        }

        static void WriteAndCommit(IndexWriter writer)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "listener test"));
            writer.AddDocument(doc);
            writer.Commit();
        }
    }
}
