using Rowles.LeanCorpus.Tests.Shared.Concurrency;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Merge concurrency: background merges cascade after adoption without a commit, and
/// <see cref="IndexWriter.ForceMerge"/> merges balanced contiguous groups concurrently and publishes once.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergeConcurrencyTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public MergeConcurrencyTests(TestDirectoryFixture fixture) => _fixture = fixture;

    public static TheoryData<int[], int, int[]> Partitions => new()
    {
        // Sizes, group limit, expected group lengths.
        { [10, 10, 10, 10, 10], 4, [2, 1, 1, 1] },
        { [10, 10, 10, 10, 100, 10, 10, 10], 3, [4, 1, 3] },
        { [5, 5, 5, 5, 5, 5, 5, 5], 2, [4, 4] },
        { [100, 1, 1, 1, 1], 2, [1, 4] },
        { [1, 2, 3], 1, [3] },
        { [7, 7], 4, [1, 1] },
    };

    [Theory(DisplayName = "Force Merge Partition: Contiguous Groups Minimise The Largest Group")]
    [MemberData(nameof(Partitions))]
    public void Partition_IsContiguousAndBalanced(int[] sizes, int maxGroups, int[] expectedLengths)
    {
        var segments = sizes.Select((size, i) => new SegmentInfo { SegmentId = $"seg_{i}", DocCount = size }).ToList();

        var groups = CommitManager.PartitionContiguous(segments, maxGroups);

        Assert.Equal(expectedLengths, groups.Select(static group => group.Count));
        Assert.Equal(segments.Select(static s => s.SegmentId), groups.SelectMany(static g => g).Select(static s => s.SegmentId));
    }

    [Theory(DisplayName = "Force Merge: Balanced Concurrent Groups Keep Document Order And Publish Once")]
    [InlineData(1)]
    [InlineData(4)]
    public void ForceMerge_KeepsDocumentOrderAndPublishesOnce(int maxConcurrentMerges)
    {
        string path = SubDir($"balanced-{maxConcurrentMerges}");
        int[] batchSizes = [40, 5, 5, 5, 60, 5, 5, 30, 5];
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            MaxConcurrentMerges = maxConcurrentMerges,
        });
        int next = 0;
        foreach (int size in batchSizes)
        {
            for (int i = 0; i < size; i++)
                writer.AddDocument(Doc(next++));
            writer.Commit();
        }
        writer.DeleteDocuments(new TermQuery("id", "3"));
        writer.Commit();
        int[] before = IdsInDocOrder(path);
        int generation = writer.CommitGeneration;
        var expectedGroups = CommitManager.PartitionContiguous(writer.CommittedSegments, 3)
            .Select(static group => group.Sum(static segment => segment.LiveDocCount))
            .ToArray();

        // A merge that may run beside others waits for a second one to start.
        var mergeThreads = new ConcurrentDictionary<int, bool>();
        using var secondStarted = new ManualResetEventSlim();
        using (var hooks = new WriterTestHooks(writer))
        {
            hooks.MergeCheckpoint = _ =>
            {
                if (!mergeThreads.TryAdd(Environment.CurrentManagedThreadId, true) || maxConcurrentMerges == 1)
                    return;
                if (mergeThreads.Count >= 2)
                    secondStarted.Set();
                secondStarted.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            };
            writer.ForceMerge(3);
        }

        Assert.Equal(maxConcurrentMerges > 1, secondStarted.IsSet);
        Assert.Equal(maxConcurrentMerges > 1, mergeThreads.Count > 1);
        Assert.Equal(generation + 1, writer.CommitGeneration);
        Assert.Equal(expectedGroups, writer.CommittedSegments.Select(static segment => segment.LiveDocCount));
        Assert.Equal(before, IdsInDocOrder(path));
        Assert.DoesNotContain(3, before);
    }

    [Theory(DisplayName = "Background Merge: MaxConcurrentMerges Limits How Many Start Together")]
    [InlineData(1, 0)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    public void MaxConcurrentMerges_LimitsMergesStartedTogether(int limit, int mostReserved)
    {
        using var directory = new MMapDirectory(SubDir($"limit-{limit}"));
        var policy = new ReservationPolicy();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = policy, MaxConcurrentMerges = limit });
        for (int batch = 0; batch < 8; batch++)
        {
            writer.AddDocument(Doc(batch));
            writer.Commit();
        }

        // The policy is asked once for every merge that may start, and is told which segments the others reserved.
        policy.Enabled = true;
        lock (writer.WriteLock)
        {
            MergeScheduler.ScheduleBackgroundMerge(writer);
            Assert.Equal(mostReserved, policy.MostReserved);
        }
        writer.WaitForMerges(TestContext.Current.CancellationToken);
    }

    private sealed class ReservationPolicy : IMergePolicy
    {
        public bool Enabled { get; set; }

        public int MostReserved { get; private set; }

        public IReadOnlyList<SegmentInfo> FindMerges(IReadOnlyList<SegmentInfo> segments, IReadOnlySet<string> protectedSegmentIds)
        {
            if (!Enabled)
                return [];
            MostReserved = Math.Max(MostReserved, protectedSegmentIds.Count);
            return [.. segments.Where(segment => !protectedSegmentIds.Contains(segment.SegmentId)).Take(2)];
        }
    }

    [Fact(DisplayName = "Merge Cascade: Adoption Schedules The Next Merge Without A Commit")]
    public void Cascade_ReachesSteadyStateWithoutCommits()
    {
        string path = SubDir("cascade");
        var policy = new PairwisePolicy();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = policy,
            MaxConcurrentMerges = 1,
        });
        for (int batch = 0; batch < 5; batch++)
        {
            for (int i = 0; i < 10; i++)
                writer.AddDocument(Doc(batch * 10 + i));
            writer.Commit();
        }
        Assert.Equal(5, writer.CommittedSegments.Count);

        policy.Enabled = true;
        MergeScheduler.ScheduleBackgroundMerge(writer);
        writer.WaitForMerges(TestContext.Current.CancellationToken);

        Assert.Single(writer.CommittedSegments);
        Assert.Equal(50, writer.CommittedSegments[0].DocCount);
        writer.Commit();
        Assert.Equal(Enumerable.Range(0, 50), IdsInDocOrder(path).Order());
    }

    [Fact(DisplayName = "Merge Cascade: Frequent Commits Do Not Deadlock With Cascading Merges")]
    public void Cascade_DoesNotDeadlockWithFrequentCommits()
    {
        // A commit schedules merges while holding the write lock, and a cascade schedules them
        // from a merge continuation; both must take the writer's locks in the same order.
        string path = SubDir("cascade-commits");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = new TieredMergePolicy(2),
            MaxConcurrentMerges = 2,
            DurableCommits = false,
        });
        const int commits = 300;
        var loop = Task.Run(() =>
        {
            for (int i = 0; i < commits; i++)
            {
                writer.AddDocument(Doc(i));
                writer.Commit();
            }
        }, TestContext.Current.CancellationToken);

        Assert.True(loop.Wait(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken),
            "Commits stopped making progress while background merges cascaded.");
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        writer.Commit();
        Assert.Equal(Enumerable.Range(0, commits), IdsInDocOrder(path).Order());
    }

    [Fact(DisplayName = "Merge Cascade: Commit Returns While A Background Merge Runs")]
    public async Task Commit_ReturnsWhileBackgroundMergeRuns()
    {
        string path = SubDir("commit-during-merge");
        var config = new IndexWriterConfig { MergePolicy = new TieredMergePolicy(2) };
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        await using var schedule = new DeterministicSchedule<WriterSyncPoint>(writer, TimeSpan.FromSeconds(30));
        schedule.Pause(new(WriterSyncPoint.MergeCheckpoint));
        using var registration = writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point == WriterSyncPoint.MergeCheckpoint && context.Detail == "stored")
                schedule.Hit(context.Owner, context.Point);
        });
        for (int batch = 0; batch < 2; batch++)
        {
            for (int i = 0; i < 10; i++)
                writer.AddDocument(Doc(batch * 10 + i));
            writer.Commit();
        }
        await schedule.WaitAsync(new(WriterSyncPoint.MergeCheckpoint), TestContext.Current.CancellationToken);

        writer.AddDocument(Doc(20));
        var stopwatch = Stopwatch.StartNew();
        writer.Commit();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Commit took {stopwatch.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.Equal(1, writer.ActiveMergeCount);
        schedule.Resume(new(WriterSyncPoint.MergeCheckpoint));
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        writer.Commit();
        Assert.Equal(Enumerable.Range(0, 21), IdsInDocOrder(path).Order());
    }

    [Theory(DisplayName = "Merge Throttle: An Update That Waits For A Merge Does Not Hold It Up")]
    [InlineData("by term")]
    [InlineData("by query")]
    [InlineData("in a batch")]
    public async Task ThrottledUpdate_LetsTheMergeFinish(string update)
    {
        string path = SubDir("throttled-update-" + update);
        // Any running merge reaches the limit.
        var config = new IndexWriterConfig { MergePolicy = new TieredMergePolicy(2), MaxPendingMergeBytes = 1 };
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        await using var schedule = new DeterministicSchedule<WriterSyncPoint>(writer, TimeSpan.FromSeconds(30));
        schedule.Pause(new(WriterSyncPoint.MergeCheckpoint));
        using var registration = writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point == WriterSyncPoint.MergeCheckpoint && context.Detail == "stored")
                schedule.Hit(context.Owner, context.Point);
        });
        for (int id = 0; id < 2; id++)
        {
            await writer.AddDocumentAsync(Doc(id), TestContext.Current.CancellationToken);
            await writer.CommitAsync(TestContext.Current.CancellationToken);
        }
        await schedule.WaitAsync(new(WriterSyncPoint.MergeCheckpoint), TestContext.Current.CancellationToken);

        var updating = Task.Run(() =>
        {
            if (update == "by term")
                writer.UpdateDocument("id", "0", Doc(5));
            else if (update == "by query")
                writer.UpdateDocuments(new TermQuery("id", "0"), Doc(5));
            else
                writer.UpdateDocuments("id", [("0", Doc(5))]);
        }, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<TimeoutException>(() => updating.WaitAsync(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));

        // The merge and other writes need the lock that the update used to hold while it waited.
        // A thread of its own, so that the time does not include waiting for a free one while other tests run.
        await Task.Factory.StartNew(writer.Commit, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        schedule.Resume(new(WriterSyncPoint.MergeCheckpoint));
        await updating.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal([1, 5], IdsInDocOrder(path).Order());
    }

    [Theory(DisplayName = "Merge Concurrency: A merge that starts while a commit is prepared never doubles documents")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergeStartedDuringPrepare_LeavesEveryDocumentOnce(bool rollBack)
    {
        var token = TestContext.Current.CancellationToken;
        string path = SubDir("merge-during-prepare-" + rollBack);
        var policy = new SwitchedMergePolicy();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = policy });
        await using var schedule = new DeterministicSchedule<WriterSyncPoint>(writer, TimeSpan.FromSeconds(30));
        schedule.Pause(new(WriterSyncPoint.MergeStarting));
        using var registration = writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point == WriterSyncPoint.MergeStarting)
                schedule.Hit(context.Owner, context.Point);
        });
        for (int id = 0; id < 2; id++)
        {
            await writer.AddDocumentAsync(Doc(id), token);
            await writer.CommitAsync(token);
        }
        await writer.AddDocumentAsync(Doc(2), token);
        PrepareCommitWhileAMergeStarts(writer, policy);
        await schedule.WaitAsync(new(WriterSyncPoint.MergeStarting), token);

        schedule.Resume(new(WriterSyncPoint.MergeStarting));
        writer.WaitForMerges(token);
        if (rollBack)
            writer.Rollback();
        await writer.CommitAsync(token);
        Assert.Equal(rollBack ? [0, 1] : [0, 1, 2], IdsInDocOrder(path).Order());

        // The next commit and merge work as usual.
        await writer.AddDocumentAsync(Doc(3), token);
        await writer.CommitAsync(token);
        writer.ForceMerge(1);
        Assert.Equal(rollBack ? [0, 1, 3] : [0, 1, 2, 3], IdsInDocOrder(path).Order());
    }

    [Theory(DisplayName = "Merge Concurrency: A rollback during a merge keeps the published documents")]
    [InlineData("a document added")]
    [InlineData("every document deleted")]
    [InlineData("every soft delete made permanent")]
    public async Task RollbackDuringAMerge_KeepsThePublishedDocuments(string change)
    {
        var token = TestContext.Current.CancellationToken;
        string path = SubDir("rollback-during-merge-" + change);
        var policy = new SwitchedMergePolicy();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = policy, SoftDeletesEnabled = true, SoftDeleteRetentionSeconds = 3600,
        });
        await using var schedule = new DeterministicSchedule<WriterSyncPoint>(writer, TimeSpan.FromSeconds(30));
        schedule.Pause(new(WriterSyncPoint.MergeStarting));
        using var registration = writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point == WriterSyncPoint.MergeStarting)
                schedule.Hit(context.Owner, context.Point);
        });
        bool soft = change == "every soft delete made permanent";
        for (int id = 0; id < 2; id++)
        {
            await writer.AddDocumentAsync(Doc(id), token);
            await writer.CommitAsync(token);
            if (soft)
                writer.SoftDeleteDocuments(new TermQuery("id", id.ToString(CultureInfo.InvariantCulture)));
        }
        await writer.CommitAsync(token);

        if (change == "a document added")
        {
            await writer.AddDocumentAsync(Doc(2), token);
        }
        else
        {
            writer.DeleteDocuments(new TermQuery("id", "0"));
            writer.DeleteDocuments(new TermQuery("id", "1"));
        }
        // Puts the change in the segments the merge reads.
        writer.GetNrtSegments();
        PrepareCommitWhileAMergeStarts(writer, policy);
        await schedule.WaitAsync(new(WriterSyncPoint.MergeStarting), token);

        writer.Rollback();
        schedule.Resume(new(WriterSyncPoint.MergeStarting));
        writer.WaitForMerges(token);
        await writer.CommitAsync(token);

        Assert.Equal(soft ? [] : [0, 1], IdsInDocOrder(path).Order());
        Assert.Equal((2, soft ? 0 : 2), (writer.CommittedSegments.Sum(static segment => segment.DocCount), writer.CommittedSegments.Sum(static segment => segment.LiveDocCount)));
        string[] kept = [.. writer.CommittedSegments.Select(static segment => segment.SegmentId)];
        Assert.All(Directory.GetFiles(path, "seg_*"), file => Assert.Contains(kept, id => SegmentReader.IsSegmentFile(id, Path.GetFileName(file))));
    }

    // Holds the preparing thread between its wait for merges and the locks, and starts a merge there, as another
    // thread's commit can.
    private static void PrepareCommitWhileAMergeStarts(IndexWriter writer, SwitchedMergePolicy policy)
    {
        var preparing = new Thread(() => writer.PrepareCommit()) { IsBackground = true };
        lock (writer.MergeIoLock)
        {
            preparing.Start();
            Assert.True(SpinWait.SpinUntil(() => (preparing.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(20)));
            policy.Enabled = true;
            MergeScheduler.ScheduleBackgroundMerge(writer);
            policy.Enabled = false;
        }
        Assert.True(preparing.Join(TimeSpan.FromSeconds(20)));
    }

    private sealed class SwitchedMergePolicy : IMergePolicy
    {
        public volatile bool Enabled;

        public IReadOnlyList<SegmentInfo> FindMerges(IReadOnlyList<SegmentInfo> segments, IReadOnlySet<string> protectedSegmentIds)
            => Enabled ? segments.Where(segment => !protectedSegmentIds.Contains(segment.SegmentId)).ToArray() : [];
    }

    private static LeanDocument Doc(int id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture), stored: true));
        document.Add(new TextField("body", $"merge concurrency document {id}", stored: true));
        return document;
    }

    private static int[] IdsInDocOrder(string path)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        var top = searcher.Search(new MatchAllDocsQuery(), 10_000, TestContext.Current.CancellationToken);
        return top.ScoreDocs
            .OrderBy(static hit => hit.DocId)
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], CultureInfo.InvariantCulture))
            .ToArray();
    }

    private string SubDir(string name)
    {
        string path = Path.Combine(_fixture.Path, name);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Merges the first two segments whenever enabled and at least two are unprotected.</summary>
    private sealed class PairwisePolicy : IMergePolicy
    {
        public volatile bool Enabled;

        public IReadOnlyList<SegmentInfo> FindMerges(IReadOnlyList<SegmentInfo> segments, IReadOnlySet<string> protectedSegmentIds)
        {
            if (!Enabled)
                return [];
            var candidates = segments.Where(segment => !protectedSegmentIds.Contains(segment.SegmentId)).Take(2).ToArray();
            return candidates.Length == 2 ? candidates : [];
        }
    }
}
