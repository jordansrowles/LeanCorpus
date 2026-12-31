using System.Globalization;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

/// <summary>
/// Segments are merged while documents are added, not only after a commit. A merge must still publish nothing, keep every
/// file that a commit or a snapshot uses, and hold nobody up.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class MergeDuringLoadTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "Merge During Load: One commit at the end leaves few segments, and the merged ones are gone")]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadWithOneCommit_LeavesFewSegments(bool compound)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, Config(compound)))
        {
            for (int id = 0; id < 1_000; id++)
                writer.AddDocument(Document(id));
            // 100 segments are written. Nothing refers to the merged ones, so their files do not wait for a commit.
            Assert.True(SpinWait.SpinUntil(() => AllWritten(writer) && SegmentsOnDisk(directory).Count <= 25, TimeSpan.FromSeconds(30)),
                $"{SegmentsOnDisk(directory).Count} segments are left.");
            Assert.Empty(Directory.GetFiles(directory.DirectoryPath, "segments_*"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(Enumerable.Range(0, 1_000), Ids(searcher));
        Assert.InRange(searcher.GetSegmentReaders().Count, 1, 25);
    }

    [Fact(DisplayName = "Merge During Load: The last commit and a snapshot keep their files, and nothing is published")]
    public void CommitAndSnapshot_KeepTheirFiles()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, Config(compound: false));
        for (int id = 0; id < 30; id++)
        {
            writer.AddDocument(Document(id));
            if (id % 10 == 9)
                writer.Commit();
        }

        var snapshot = writer.CreateSnapshot();
        writer.WaitForMerges();
        for (int id = 30; id < 600; id++)
            writer.AddDocument(Document(id));
        Assert.True(SpinWait.SpinUntil(() =>
        {
            // The last flushes can start merges too, and those delete files while they are copied below.
            if (!AllWritten(writer))
                return false;
            writer.WaitForMerges();
            return writer.UnpublishedMergeOutputs.Count > 0;
        }, TimeSpan.FromSeconds(30)));

        // A process that stopped here would leave exactly this folder.
        using (var stopped = NewDirectory())
        {
            foreach (string file in Directory.GetFiles(directory.DirectoryPath).Where(static file => !file.EndsWith(".lock", StringComparison.Ordinal)))
                File.Copy(file, Path.Combine(stopped.DirectoryPath, Path.GetFileName(file)));
            using (var before = new IndexSearcher(stopped))
                Assert.Equal(Enumerable.Range(0, 30), Ids(before));
            using (var reopened = new IndexWriter(stopped, Config(compound: false)))
            {
                reopened.AddDocument(Document(30));
                reopened.Commit();
            }

            using var after = new IndexSearcher(stopped);
            Assert.Equal(Enumerable.Range(0, 31), Ids(after));
        }

        writer.Commit();
        using (var held = new IndexSearcher(directory, snapshot.Segments))
            Assert.Equal(Enumerable.Range(0, 30), Ids(held));
        using (var searcher = new IndexSearcher(directory))
            Assert.Equal(Enumerable.Range(0, 600), Ids(searcher));
        writer.ReleaseSnapshot(snapshot);
    }

    [Theory(DisplayName = "Merge During Load: Segments handed out keep their files until the next commit")]
    [InlineData(false)]
    [InlineData(true)]
    public void SegmentsHandedOut_KeepTheirFiles(bool compound)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, Config(compound));
        using var release = new ManualResetEventSlim();
        int merges = 0;
        using (writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point != WriterSyncPoint.MergeStarting)
                return;
            Interlocked.Increment(ref merges);
            release.Wait(TimeSpan.FromSeconds(30));
        }))
        {
            // One at a time, so that a merge starts however slowly the first flushes run.
            int next = 0;
            while (Volatile.Read(ref merges) == 0 && next < 5_000)
            {
                writer.AddDocument(Document(next++));
                SpinWait.SpinUntil(() => AllWritten(writer), TimeSpan.FromSeconds(5));
            }

            // The searcher opens the files itself, so the merge can end between the two calls.
            var segments = writer.GetNrtSegments();
            release.Set();
            writer.WaitForMerges(TestContext.Current.CancellationToken);
            var current = writer.GetNrtSegments().Select(static segment => segment.SegmentId).ToHashSet();
            string[] merged = [.. segments.Select(static segment => segment.SegmentId).Where(id => !current.Contains(id))];
            Assert.NotEmpty(merged);
            using (var searcher = new IndexSearcher(directory, segments))
                Assert.Equal(Enumerable.Range(0, next), Ids(searcher));

            writer.Commit();
            Assert.Empty(SegmentsOnDisk(directory).Intersect(merged));
        }
    }

    [Fact(DisplayName = "Merge During Load: Asking for the segments after every few documents does not pile them up")]
    public void SegmentsAskedForOften_AreMerged()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, Config(compound: false));
        int most = 0;
        for (int id = 0; id < 400; id++)
        {
            writer.AddDocument(Document(id));
            if (id % 4 != 3)
                continue;
            // Each call writes these four documents as a segment of their own.
            var segments = writer.GetNrtSegments();
            most = Math.Max(most, segments.Count);
            if (id % 40 == 39)
            {
                using var searcher = new IndexSearcher(directory, segments);
                Assert.Equal(Enumerable.Range(0, id + 1), Ids(searcher));
                writer.WaitForMerges(TestContext.Current.CancellationToken);
            }
        }

        Assert.InRange(most, 2, 50);
        Assert.Empty(Directory.GetFiles(directory.DirectoryPath, "segments_*"));
    }

    [Theory(DisplayName = "Merge During Load: Preparing, merging everything and compacting end while other threads add documents")]
    [InlineData("prepare")]
    [InlineData("force")]
    [InlineData("compact")]
    public async Task WaitingForMerges_Ends(string operation)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, Config(compound: false));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int next = 0;
        Task[] loads = [.. Enumerable.Range(0, 3).Select(_ => OnOwnThread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                for (int i = 0; i < 10; i++)
                    writer.AddDocument(Document(Interlocked.Increment(ref next) - 1));
                // Each operation writes the segments that wait, and on a busy machine thousands would take most of the time.
                do
                    stop.Token.WaitHandle.WaitOne(30);
                while (!stop.IsCancellationRequested && writer.FlushCoordinator.PendingCountUnlocked > 20);
            }
        }))];
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref next) > 0, TimeSpan.FromSeconds(30)));
            for (int round = 0; round < 5; round++)
            {
                var call = OnOwnThread(() =>
                {
                    switch (operation)
                    {
                        case "prepare": writer.PrepareCommit(); writer.Commit(); break;
                        case "force": writer.ForceMerge(1); break;
                        default: writer.Compact(); break;
                    }
                });
                await call.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            await stop.CancelAsync();
        }

        await Task.WhenAll(loads);
        writer.Commit();
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(next, searcher.Count(new MatchAllDocsQuery()));
    }

    [Theory(DisplayName = "Merge During Load: No merge starts while an operation waits for the running ones")]
    [InlineData("prepare")]
    [InlineData("force")]
    [InlineData("compact")]
    public async Task WaitingOperation_HoldsBackNewMerges(string operation)
    {
        using var directory = NewDirectory();
        var config = Config(compound: false);
        config.MaxConcurrentMerges = 32;
        using var writer = new IndexWriter(directory, config);
        using var release = new ManualResetEventSlim();
        int merges = 0;
        using (writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point != WriterSyncPoint.MergeStarting)
                return;
            Interlocked.Increment(ref merges);
            release.Wait(TimeSpan.FromSeconds(30));
        }))
        {
            int next = 0;
            while (next < 200)
                writer.AddDocument(Document(next++));
            Assert.True(SpinWait.SpinUntil(() => AllWritten(writer) && Volatile.Read(ref merges) > 0, TimeSpan.FromSeconds(30)));
            var call = OnOwnThread(() =>
            {
                switch (operation)
                {
                    case "prepare": writer.PrepareCommit(); writer.Commit(); break;
                    case "force": writer.ForceMerge(1); break;
                    default: writer.Compact(); break;
                }
            });
            try
            {
                Assert.True(SpinWait.SpinUntil(() => writer.MergeWaiterCount == 1, TimeSpan.FromSeconds(30)));
                // Scheduled ones: those may reach the point above only later. None can end before they are released.
                int scheduled = Volatile.Read(ref writer.RunningMergeCount);
                // Enough new segments for more merges, and there is room for them.
                for (int i = 0; i < 300; i++)
                    writer.AddDocument(Document(next++));
                Assert.True(SpinWait.SpinUntil(() => AllWritten(writer), TimeSpan.FromSeconds(30)));
                Assert.Equal(scheduled, Volatile.Read(ref writer.RunningMergeCount));
            }
            finally
            {
                release.Set();
            }

            await call.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal(0, writer.MergeWaiterCount);
            writer.Commit();
            using var searcher = new IndexSearcher(directory);
            Assert.Equal(Enumerable.Range(0, next), Ids(searcher));
        }
    }

    [Theory(DisplayName = "Merge During Load: A commit waits for the documents before it, not for those that keep coming")]
    [InlineData("commit")]
    [InlineData("prepare")]
    [InlineData("force")]
    [InlineData("compact")]
    public async Task Commit_DoesNotWaitForLaterDocuments(string operation)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, Config(compound: false));
        int next = 0, flushes = 0, adding = 0;
        bool stopped = false;
        // While a segment is written, another thread fills the next one. So there is always one more to write.
        using (writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point != WriterSyncPoint.PhysicalFlushStarted)
                return;
            Interlocked.Increment(ref adding);
            if (Volatile.Read(ref stopped))
            {
                Interlocked.Decrement(ref adding);
                return;
            }
            Interlocked.Increment(ref flushes);
            var add = new Thread(() =>
            {
                AddTen();
                Interlocked.Decrement(ref adding);
            });
            add.Start();
            // Once its ten documents are in, the thread may itself have to wait for this segment.
            add.Join(TimeSpan.FromSeconds(1));
        }))
        {
            var call = OnOwnThread(() =>
            {
                lock (writer.WriteLock) // As the operation holds it, so that the first segment is not written before.
                {
                    AddTen();
                    switch (operation)
                    {
                        case "commit": writer.Commit(); break;
                        case "prepare": writer.PrepareCommit(); break;
                        case "force": writer.ForceMerge(1); break;
                        default: writer.Compact(); break;
                    }
                }
            });
            try
            {
                await call.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            }
            finally
            {
                Volatile.Write(ref stopped, true);
            }
        }

        if (operation == "prepare")
            writer.Commit();
        Assert.True(flushes > 0);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref adding) == 0 && AllWritten(writer), TimeSpan.FromSeconds(20)));
        writer.Commit();
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(Enumerable.Range(0, next), Ids(searcher));

        void AddTen()
        {
            for (int i = 0; i < 10; i++)
                writer.AddDocument(Document(Interlocked.Increment(ref next) - 1));
        }
    }

    [Theory(DisplayName = "Merge During Load: Random changes, commits, prepared commits and rollbacks keep the right documents")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void RandomChanges_KeepTheRightDocuments(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        using var directory = NewDirectory();
        var config = Config(compound: seed % 2 == 0);
        config.MaxConcurrentMerges = (seed % 3) + 1;
        using var writer = new IndexWriter(directory, config);
        // The changes in the last commit, and the ones made since.
        var published = new Dictionary<string, int>();
        List<(string Key, int? Value)> prepared = [], since = [];
        bool isPrepared = false;
        for (int step = 0; step < 3_000; step++)
        {
            string key = $"k{random.Next(300)}";
            int action = random.Next(1_000);
            if (action < 700)
            {
                writer.UpdateDocument("id", key, Document(step, key));
                since.Add((key, step));
            }
            else if (action < 950)
            {
                writer.DeleteDocuments(new TermQuery("id", key));
                since.Add((key, null));
            }
            else if (action < 970 && !isPrepared)
            {
                writer.PrepareCommit();
                (prepared, since, isPrepared) = (since, [], true);
            }
            else if (action < 980 && isPrepared)
            {
                writer.Rollback();
                (prepared, isPrepared) = ([], false);
            }
            else if (action >= 990)
            {
                writer.Commit();
                Apply(published, prepared);
                if (!isPrepared)
                    Apply(published, since);
                if (!isPrepared)
                    since = [];
                (prepared, isPrepared) = ([], false);
                AssertPublished(directory, published);
            }
        }

        writer.Commit();
        Apply(published, prepared);
        if (isPrepared)
            writer.Commit();
        Apply(published, since);
        AssertPublished(directory, published);

        static void Apply(Dictionary<string, int> state, List<(string Key, int? Value)> changes)
        {
            foreach (var (key, value) in changes)
            {
                if (value is { } added)
                    state[key] = added;
                else
                    state.Remove(key);
            }
        }
    }

    #region Helpers

    private static void AssertPublished(MMapDirectory directory, Dictionary<string, int> expected)
    {
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(expected.Values.Order(), Ids(searcher));
    }

    /// <summary>Runs an operation at once, also while other tests keep every pool thread waiting.</summary>
    private static Task OnOwnThread(Action operation) =>
        Task.Factory.StartNew(operation, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private MMapDirectory NewDirectory() => new(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N")));

    private static IndexWriterConfig Config(bool compound) => new()
    {
        MaxBufferedDocs = 10,
        MergePolicy = new TieredMergePolicy(4),
        UseCompoundFile = compound,
    };

    private static LeanDocument Document(int number, string? key = null)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", key ?? $"{number}"));
        document.Add(new StringField("number", $"{number}", stored: true));
        document.Add(new TextField("body", $"leeds york {number % 7}"));
        document.Add(new NumericField("price", number));
        return document;
    }

    /// <summary>
    /// Whether every full segment is written and was offered for merging. A flush that ends while another thread has the
    /// write lock leaves that to the next change, so without one the test has to do it.
    /// </summary>
    private static bool AllWritten(IndexWriter writer)
    {
        writer.FlushCoordinator.OfferForMerging();
        return writer.FlushCoordinator.PendingCount == 0;
    }

    private static HashSet<string> SegmentsOnDisk(MMapDirectory directory)
        => [.. Directory.GetFiles(directory.DirectoryPath, "seg_*").Select(static file => Path.GetFileName(file).Split('.')[0].Split("_gen_")[0])];

    private static int[] Ids(IndexSearcher searcher)
        => [.. searcher.Search(new MatchAllDocsQuery(), 10_000).ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["number"][0], CultureInfo.InvariantCulture)).Order()];

    #endregion
}
