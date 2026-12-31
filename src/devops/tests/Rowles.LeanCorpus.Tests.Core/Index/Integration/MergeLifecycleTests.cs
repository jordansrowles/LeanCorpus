using static Rowles.LeanCorpus.Tests.Core.Index.NumberedDocuments;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Foundation;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Merge cancellation and disposal contracts (ADR057): disposal stops running merges at the next
/// checkpoint, partial and unpublished merge output is deleted, and <see cref="IndexWriter.WaitForMerges"/>
/// observes every running merge.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergeLifecycleTests : IClassFixture<TestDirectoryFixture>
{
    private const int BatchSize = 200;
    private static readonly TimeSpan DisposeBudget = TimeSpan.FromSeconds(2);
    private readonly TestDirectoryFixture _fixture;

    public MergeLifecycleTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory(DisplayName = "Merge Lifecycle: Dispose Stops A Running Background Merge And Deletes Its Partial Output")]
    [InlineData("postings")]
    [InlineData("stored")]
    [InlineData("doc-values")]
    [InlineData("finalise")]
    public void Dispose_StopsRunningMergeAndDeletesPartialOutput(string stage)
    {
        string path = SubDir($"dispose-{stage}");
        using var blocked = new ManualResetEventSlim();
        var config = Config(new TieredMergePolicy(2));
        var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, config);
        try
        {
            using var hooks = new WriterTestHooks(writer);
            hooks.MergeCheckpoint = reached =>
            {
                if (reached != stage)
                    return;
                blocked.Set();
                // Stand-in for a long merge stage: only cancellation releases it.
                writer.MergeCts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            };
            Seed(writer, batches: 2);
            Assert.True(blocked.Wait(TimeSpan.FromSeconds(30)), $"Merge did not reach the {stage} checkpoint.");

            var stopwatch = Stopwatch.StartNew();
            writer.Dispose();
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed < DisposeBudget, $"Dispose took {stopwatch.Elapsed.TotalMilliseconds:F0} ms.");
        }
        finally
        {
            writer.Dispose();
            directory.Dispose();
        }

        AssertPhysicalSegmentsMatchLatestCommit(path);
        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: Dispose Deletes Adopted Merge Output That Was Never Published")]
    public void Dispose_DeletesAdoptedUnpublishedOutput()
    {
        string path = SubDir("dispose-adopted");
        string merged;
        HashSet<string> published;
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(new TieredMergePolicy(2))))
        {
            Seed(writer, batches: 2);
            writer.WaitForMerges(TestContext.Current.CancellationToken);
            merged = Assert.Single(writer.CommittedSegments).SegmentId;
            published = LatestCommitSegments(path);
            Assert.Equal(2, published.Count);
            Assert.DoesNotContain(merged, published);
            Assert.NotEmpty(Directory.GetFiles(path, merged + ".*"));
        }

        Assert.Equal(published, LatestCommitSegments(path));
        Assert.Empty(Directory.GetFiles(path, merged + ".*"));
        AssertPhysicalSegmentsMatchLatestCommit(path);
        Assert.Equal(Expected(2 * BatchSize), Ids(path));

        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(NoMergePolicy.Instance)))
        {
            writer.AddDocument(Doc(2 * BatchSize));
            writer.Commit();
        }
        Assert.Equal(Expected(2 * BatchSize + 1), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: Foreground Merge After Cancellation Throws And Leaves No Output")]
    public void ForegroundMergeAfterCancellation_ThrowsAndLeavesNoOutput()
    {
        string path = SubDir("foreground-cancelled");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(NoMergePolicy.Instance));
        Seed(writer, batches: 2);

        writer.MergeCts.Cancel();

        Assert.Throws<ObjectDisposedException>(() => writer.ForceMerge(1));
        AssertPhysicalSegmentsMatchLatestCommit(path);
        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Theory(DisplayName = "Merge Lifecycle: Closing Stops A Merge That The Caller Is Waiting For")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispose_StopsForegroundMergeAndImport(bool import)
    {
        string path = SubDir($"foreground-dispose-{import}");
        string source = SubDir($"foreground-dispose-source-{import}");
        using var sourceDirectory = new MMapDirectory(source);
        using (var sourceWriter = new IndexWriter(sourceDirectory, Config(NoMergePolicy.Instance)))
            Seed(sourceWriter, batches: 1);
        using var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, Config(NoMergePolicy.Instance));
        using var blocked = new ManualResetEventSlim();
        Seed(writer, batches: 2);
        // Stand-in for a long merge: only closing the writer ends it early.
        using var hooks = new WriterTestHooks(writer);
        hooks.MergeCheckpoint = _ =>
        {
            if (blocked.IsSet)
                return;
            blocked.Set();
            writer.MergeCts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(6));
        };

        var merging = Task.Run(() =>
        {
            if (import)
                writer.AddIndexes(sourceDirectory);
            else
                writer.ForceMerge(1);
        }, TestContext.Current.CancellationToken);
        Assert.True(blocked.Wait(TimeSpan.FromSeconds(10)));
        var stopwatch = Stopwatch.StartNew();
        writer.Dispose();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < DisposeBudget, $"Dispose took {stopwatch.Elapsed.TotalMilliseconds:F0} ms.");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => merging);
        AssertPhysicalSegmentsMatchLatestCommit(path);
        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Theory(DisplayName = "Merge Lifecycle: Metrics That Throw Do Not Lose A Finished Merge")]
    [InlineData(true)]
    [InlineData(false)]
    public void MetricsThatThrow_DoNotLoseTheMerge(bool cancelled)
    {
        string path = SubDir($"metrics-throw-{cancelled}");
        var config = Config(new TieredMergePolicy(2));
        config.Metrics = new ThrowingMergeMetrics(cancelled ? new OperationCanceledException("metrics") : new InvalidOperationException("metrics"));
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, config))
        {
            Seed(writer, batches: 2);
            writer.WaitForMerges(TestContext.Current.CancellationToken);
            Assert.Single(writer.CommittedSegments);
            writer.AddDocument(Doc(2 * BatchSize));
            writer.Commit();
            writer.ForceMerge(1);
        }

        AssertPhysicalSegmentsMatchLatestCommit(path);
        Assert.Equal(Expected(2 * BatchSize + 1), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: Long Passes Over Columns, Files And Vectors Can Be Cancelled")]
    public void LongPasses_CheckForCancellation()
    {
        string path = SubDir("long-passes");
        using var directory = new MMapDirectory(path);
        var config = Config(NoMergePolicy.Instance);
        config.Schema = new IndexSchema { DefaultUsage = FieldUsage.Sort };
        using var writer = new IndexWriter(directory, config);
        const int documents = 1_500;
        for (int i = 0; i < 2 * documents; i++)
        {
            var document = Doc(i);
            document.Add(new NumericField("price", i));
            document.Add(new Int64Field("count", i));
            document.Add(new StringField("kind", $"kind{i % 5}", stored: false));
            document.Add(new VectorField("vector", new ReadOnlyMemory<float>([1f, i, 2f])));
            writer.AddDocument(document);
            if ((i + 1) % documents == 0)
                writer.Commit();
        }

        var reached = new Dictionary<string, int>(StringComparer.Ordinal);
        using var hooks = new WriterTestHooks(writer);
        hooks.MergeCheckpoint = stage => reached[stage] = reached.GetValueOrDefault(stage) + 1;
        writer.ForceMerge(1);

        // Two sources with three kinds of payload each, then one check for each 1,024 of 3,000 documents.
        Assert.True(reached["stored"] >= 1 + 6 + 2, $"stored: {reached["stored"]}");
        int columnFiles = Directory.GetFiles(path, $"{writer.CommittedSegments.Single().SegmentId}.dv*").Length;
        Assert.True(columnFiles >= 3, $"{columnFiles} column files");
        Assert.True(reached["doc-values"] >= 1 + 3 + columnFiles, $"doc-values: {reached["doc-values"]}");
        Assert.True(reached["vectors"] >= 1 + 2, $"vectors: {reached["vectors"]}");
    }

    private sealed class ThrowingMergeMetrics(Exception failure) : IMetricsCollector
    {
        public void RecordSearchLatency(TimeSpan elapsed) { }
        public void RecordCacheHit() { }
        public void RecordCacheMiss() { }
        public void RecordFlush(TimeSpan elapsed) { }
        public void RecordCommit(TimeSpan elapsed) { }
        public void RecordMerge(TimeSpan elapsed, int segmentsMerged) => throw failure;
        public MetricsSnapshot GetSnapshot() => NullMetricsCollector.Instance.GetSnapshot();
    }

    [Fact(DisplayName = "Merge Lifecycle: WaitForMerges Returns Once Running Merges Finish")]
    public void WaitForMerges_ReturnsOnceRunningMergesFinish()
    {
        string path = SubDir("wait");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(new TieredMergePolicy(2)));

        // Nothing runs yet, so there is nothing to wait for.
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        int started = 0;
        using var merging = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var hooks = new WriterTestHooks(writer);
        hooks.MergeStarting = () =>
        {
            Interlocked.Increment(ref started);
            merging.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        Seed(writer, batches: 4);
        Assert.True(merging.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var token = TestContext.Current.CancellationToken;
        using (var waiter = new DedicatedThreadOperation(() => writer.WaitForMerges(token), "wait-for-merges"))
        {
            try { waiter.WaitUntilBlocked(); }
            finally { release.Set(); }
        }

        Assert.Equal(0, writer.ActiveMergeCount);
        Assert.True(started > 0);
        Assert.True(writer.CommittedSegments.Count < 4, $"{writer.CommittedSegments.Count} segments after {started} merges");
        writer.Commit();
        Assert.Equal(Expected(4 * BatchSize), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: WaitForMerges Honours Cancellation Without Stopping The Merge")]
    public void WaitForMerges_HonoursCancellation()
    {
        string path = SubDir("wait-cancelled");
        using var release = new ManualResetEventSlim();
        using var blocked = new ManualResetEventSlim();
        var config = Config(new TieredMergePolicy(2));
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        using var hooks = new WriterTestHooks(writer);
        hooks.MergeCheckpoint = stage =>
        {
            if (stage != "stored")
                return;
            blocked.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        Seed(writer, batches: 2);
        Assert.True(blocked.Wait(TimeSpan.FromSeconds(30)));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.ThrowsAny<OperationCanceledException>(() => writer.WaitForMerges(cancellation.Token));
        Assert.Equal(1, writer.ActiveMergeCount);

        release.Set();
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        writer.Commit();
        Assert.Single(LatestCommitSegments(path));
        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Theory(DisplayName = "Merge Lifecycle: Reserved Merge Bytes Return To Zero After Completion, Cancellation And Failure")]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("fail")]
    public void ReservedMergeBytes_ReturnToZero(string outcome)
    {
        string path = SubDir($"reserved-bytes-{outcome}");
        long observed = 0;
        var config = Config(new TieredMergePolicy(2));
        var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, config);
        try
        {
            using var hooks = new WriterTestHooks(writer);
            hooks.MergeCheckpoint = stage =>
            {
                if (stage != "stored")
                    return;
                Interlocked.Exchange(ref observed, Interlocked.Read(ref writer.ReservedMergeBytes));
                if (outcome == "cancel")
                    writer.MergeCts.Cancel();
                else if (outcome == "fail")
                    throw new IOException("injected merge failure");
            };
            Seed(writer, batches: 2);
            writer.WaitForMerges(TestContext.Current.CancellationToken);

            Assert.True(Interlocked.Read(ref observed) > 0, "The merge did not reserve its source bytes.");
            Assert.Equal(0, Interlocked.Read(ref writer.ReservedMergeBytes));
            Assert.False(writer.ShouldThrottleForMerge());
        }
        finally
        {
            try
            {
                writer.Dispose();
            }
            catch (Exception ex) when (outcome == "fail" && ex is IOException)
            {
                // The injected failure is reported again by disposal.
            }
            directory.Dispose();
        }

        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: WaitForMerges Rejects A Disposed Writer")]
    public void WaitForMerges_RejectsDisposedWriter()
    {
        string path = SubDir("wait-disposed");
        var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, Config(NoMergePolicy.Instance));
        writer.Dispose();
        directory.Dispose();

        Assert.Throws<ObjectDisposedException>(() => writer.WaitForMerges(TestContext.Current.CancellationToken));
    }

    private static IndexWriterConfig Config(IMergePolicy policy) => new()
    {
        MergePolicy = policy,
        UseCompoundFile = false,
    };

    private static void Seed(IndexWriter writer, int batches)
    {
        for (int batch = 0; batch < batches; batch++)
        {
            for (int i = 0; i < BatchSize; i++)
                writer.AddDocument(Doc(batch * BatchSize + i));
            writer.Commit();
        }
    }

    private static LeanDocument Doc(int id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture), stored: true));
        document.Add(new TextField("body", $"science common document {id} term{id % 97}", stored: true));
        document.Add(new Int64Field("n", id, stored: false));
        return document;
    }

    private static int[] Expected(int count) => Enumerable.Range(0, count).ToArray();

    private static HashSet<string> LatestCommitSegments(string path)
    {
        int generation = Directory.GetFiles(path, "segments_*")
            .Select(file => Path.GetFileName(file)["segments_".Length..])
            .Where(suffix => int.TryParse(suffix, out _))
            .Select(int.Parse)
            .Max();
        string json = File.ReadAllText(Path.Combine(path, $"segments_{generation}")).TrimStart('\uFEFF');
        int checksum = json.IndexOf("\n#crc32", StringComparison.Ordinal);
        if (checksum >= 0)
            json = json[..checksum];
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("Segments").EnumerateArray()
            .Select(static segment => segment.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static void AssertPhysicalSegmentsMatchLatestCommit(string path)
    {
        var physical = SegmentFileSet.FindSegmentIds(Directory.GetFiles(path).Select(Path.GetFileName).OfType<string>());
        Assert.Equal(
            LatestCommitSegments(path).Order(StringComparer.Ordinal),
            physical.Order(StringComparer.Ordinal));
    }

    private string SubDir(string name)
    {
        string path = Path.Combine(_fixture.Path, name);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        return path;
    }
}
