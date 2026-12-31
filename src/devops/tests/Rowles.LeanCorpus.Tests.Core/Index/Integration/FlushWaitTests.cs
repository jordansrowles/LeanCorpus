using System.Globalization;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

/// <summary>
/// Writing buffered documents can take seconds after a fast load. Whoever has to wait for that must not keep updates and
/// deletes waiting too.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class FlushWaitTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(20);

    [Theory(DisplayName = "Flush Wait: An update goes on while another thread waits for buffered documents to be written")]
    [InlineData("commit")]
    [InlineData("prepare")]
    [InlineData("refresh")]
    [InlineData("snapshot")]
    public void Update_GoesOnDuringTheWait(string operation)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 10, MergePolicy = NoMergePolicy.Instance });
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        using (BlockFlushes(writer, started, release))
        {
            for (int id = 0; id < 10; id++)
                writer.AddDocument(Document(id, "old"));
            Assert.True(started.Wait(s_limit, TestContext.Current.CancellationToken));

            Exception? failure = null;
            var waiting = new Thread(() =>
            {
                try { Run(writer, operation); }
                catch (Exception exception) { failure = exception; }
            }) { IsBackground = true };
            waiting.Start();
            Assert.True(SpinWait.SpinUntil(() => (waiting.ThreadState & ThreadState.WaitSleepJoin) != 0, s_limit));

            var update = new Thread(() => writer.UpdateDocument("id", "3", Document(3, "new"))) { IsBackground = true };
            update.Start();
            bool updated = update.Join(s_limit);
            bool stillWaiting = waiting.IsAlive;
            release.Set();
            Assert.True(waiting.Join(s_limit));
            Assert.True(update.Join(s_limit));

            Assert.Null(failure);
            Assert.True(updated, "The update waited for the flush.");
            Assert.True(stillWaiting, "The operation did not wait for the flush.");
        }

        // The update came after the first commit began, so it is in the next one. Neither half of it is in the first.
        if (operation is "commit" or "prepare")
        {
            if (operation == "prepare")
                writer.Commit();
            Assert.Equal((10, 0), Count(directory));
        }

        writer.Commit();
        Assert.Equal((9, 1), Count(directory));
    }

    [Fact(DisplayName = "Flush Wait: A refresh and a snapshot do not show an update that came after them")]
    public void View_HasNoLaterUpdate()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        writer.AddDocument(Document(0, "old"));
        using (DuringTheNextFlush(writer, () => writer.UpdateDocument("id", "0", Document(0, "new"))))
        {
            using var view = new IndexSearcher(directory, writer.GetNrtSegments());
            Assert.Equal((1, 0), Count(view));
        }

        using (var view = new IndexSearcher(directory, writer.GetNrtSegments()))
            Assert.Equal((0, 1), Count(view));

        writer.AddDocument(Document(1, "old"));
        IndexSnapshot snapshot;
        using (DuringTheNextFlush(writer, () => writer.UpdateDocument("id", "1", Document(1, "new"))))
            snapshot = writer.CreateSnapshot();
        using (var view = new IndexSearcher(directory, snapshot.Segments))
            Assert.Equal((1, 1), Count(view));
        writer.ReleaseSnapshot(snapshot);
        writer.Commit();
        Assert.Equal((0, 2), Count(directory));
    }

    [Theory(DisplayName = "Flush Wait: Updates during a commit that fails are in the next one, and so is what the commit had")]
    [InlineData(false, "commit")]
    [InlineData(true, "commit")]
    [InlineData(false, "compact")]
    [InlineData(false, "force")]
    public void FailedCommit_KeepsBothSides(bool prepare, string next)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        for (int id = 0; id < 4; id++)
            writer.AddDocument(Document(id, "old"));
        writer.Commit();

        writer.DeleteDocuments(new TermQuery("id", "0"));
        writer.UpdateDocument("id", "1", Document(1, "new"));
        using (DuringTheNextFlush(writer, () =>
        {
            writer.DeleteDocuments(new TermQuery("id", "2"));
            writer.UpdateDocument("id", "3", Document(3, "new"));
            // The same term as before the commit, so the later delete must not hide the earlier one.
            writer.UpdateDocument("id", "1", Document(1, "new"));
        }))
        using (var fault = new FailingDeletionFile(directory.DirectoryPath))
        {
            Assert.Throws<IOException>(prepare ? writer.PrepareCommit : writer.Commit);
            Assert.True(fault.Failed);
        }

        Assert.Equal((4, 0), Count(directory));
        writer.UpdateDocument("id", "3", Document(3, "new"));
        switch (next)
        {
            case "commit": writer.Commit(); break;
            case "compact": writer.Compact(); break;
            default: writer.ForceMerge(1); break;
        }

        Assert.Equal((0, 2), Count(directory));
    }

    [Theory(DisplayName = "Flush Wait: A delete during a commit is a change that the next commit shows to an open searcher manager")]
    [InlineData(false)]
    [InlineData(true)]
    public void DeleteDuringCommit_IsAChange(bool prepare)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        writer.AddDocument(Document(0, "old"));
        writer.AddDocument(Document(1, "old"));
        using (DuringTheNextFlush(writer, () => writer.DeleteDocuments(new TermQuery("id", "0"))))
        {
            if (prepare)
                writer.PrepareCommit();
            writer.Commit();
        }

        using var manager = new SearcherManager(directory);
        Assert.Equal((2, 0), manager.UsingSearcher(Count));
        writer.Commit();
        Assert.True(manager.MaybeRefresh());
        Assert.Equal((1, 0), manager.UsingSearcher(Count));
    }

    [Fact(DisplayName = "Flush Wait: Random changes during commits, rollbacks, refreshes and snapshots are wholly before or wholly after")]
    public void RandomChanges_AreOnOneSide()
    {
        int during = 0;
        for (int seed = 0; seed < 30; seed++)
        {
            var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
            using var directory = NewDirectory();
            using var writer = new IndexWriter(directory, new IndexWriterConfig
            {
                DurableCommits = false,
                MaxBufferedDocs = seed % 3 == 0 ? 2 : 1_000,
                // The flush waits for the changes made during it, so those must not wait for the flush.
                MaxConcurrentFlushes = 4,
            });
            writer.Commit();

            // The state of each document that is live: in the last commit, in the writer, and the changes since preparing.
            var published = new SortedDictionary<int, int>();
            var working = new SortedDictionary<int, int>();
            var sincePrepared = new List<(int Id, int Version)>();
            SortedDictionary<int, int>? prepared = null;
            int version = 0;
            string log = $"seed {seed}:";

            for (int step = 0; step < 40; step++)
            {
                for (int i = random.Next(3); i > 0; i--)
                    Change();
                int operation = random.Next(6);
                log += $" {operation}";
                // A flush that starts before the operation would run its changes before it too.
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    writer.FlushCoordinator.OfferForMerging();
                    return writer.FlushCoordinator.PendingCount == 0;
                }, s_limit));
                SortedDictionary<int, int> before = new(working);
                bool changed = false;
                using (DuringTheNextFlush(writer, () =>
                {
                    changed = true;
                    for (int i = random.Next(4); i > 0; i--)
                        Change();
                }))
                {
                    switch (operation)
                    {
                        case 0:
                            using (var view = new IndexSearcher(directory, writer.GetNrtSegments()))
                                Assert.Equal((log, Text(before)), (log, Text(view)));
                            break;
                        case 1:
                            var snapshot = writer.CreateSnapshot();
                            using (var view = new IndexSearcher(directory, snapshot.Segments))
                                Assert.Equal((log, Text(before)), (log, Text(view)));
                            writer.ReleaseSnapshot(snapshot);
                            break;
                        case 2 when prepared is null:
                            int unprepared = sincePrepared.Count;
                            writer.PrepareCommit();
                            prepared = before;
                            sincePrepared.RemoveRange(0, unprepared);
                            break;
                        case 3 when prepared is not null:
                            writer.Rollback();
                            prepared = null;
                            working = new(published);
                            sincePrepared.ForEach(change => Apply(working, change));
                            break;
                        default:
                            writer.Commit();
                            published = prepared ?? before;
                            prepared = null;
                            break;
                    }
                }

                during += changed ? 1 : 0;
                using var searcher = new IndexSearcher(directory);
                Assert.Equal((log, Text(published)), (log, Text(searcher)));
            }

            writer.Commit();
            writer.Commit();
            using var last = new IndexSearcher(directory);
            Assert.Equal((log, Text(working)), (log, Text(last)));

            void Change()
            {
                int id = random.Next(5);
                bool delete = random.Next(4) == 0;
                (int Id, int Version) change = (id, delete ? 0 : ++version);
                log += delete ? $" -{id}" : $" {id}={version}";
                if (delete)
                    writer.DeleteDocuments(new TermQuery("id", id.ToString(CultureInfo.InvariantCulture)));
                else
                    writer.UpdateDocument("id", id.ToString(CultureInfo.InvariantCulture), Document(id, version.ToString(CultureInfo.InvariantCulture)));
                Apply(working, change);
                sincePrepared.Add(change);
            }
        }

        Assert.True(during > 150, $"Only {during} operations had changes during them.");

        static void Apply(SortedDictionary<int, int> state, (int Id, int Version) change)
        {
            if (change.Version == 0)
                state.Remove(change.Id);
            else
                state[change.Id] = change.Version;
        }
    }

    [Fact(DisplayName = "Flush Wait: Publishing a prepared commit does not wait for later documents")]
    public void PreparedCommit_DoesNotWait()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 10, MergePolicy = NoMergePolicy.Instance });
        writer.AddDocument(Document(0, "old"));
        writer.PrepareCommit();

        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        using (BlockFlushes(writer, started, release))
        {
            for (int id = 1; id < 11; id++)
                writer.AddDocument(Document(id, "old"));
            Assert.True(started.Wait(s_limit, TestContext.Current.CancellationToken));

            var publish = new Thread(writer.Commit) { IsBackground = true };
            publish.Start();
            bool published = publish.Join(s_limit);
            release.Set();
            Assert.True(publish.Join(s_limit));
            Assert.True(published, "Publishing waited for the flush.");
        }

        using (var searcher = new IndexSearcher(directory))
            Assert.Equal(1, searcher.Search(new MatchAllDocsQuery(), 20).TotalHits);
        writer.Commit();
        using var after = new IndexSearcher(directory);
        Assert.Equal(11, after.Search(new MatchAllDocsQuery(), 20).TotalHits);
    }

    [Theory(DisplayName = "Flush Wait: Nobody waits for documents that came later and are still being written")]
    [InlineData("commit")]
    [InlineData("prepare")]
    [InlineData("refresh")]
    [InlineData("snapshot")]
    public async Task LaterFlush_IsNotWaitedFor(string operation)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MaxBufferedDocs = 2, IndexingConcurrency = 1, MaxConcurrentFlushes = 2, MergePolicy = NoMergePolicy.Instance
        });
        using var laterStarted = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int flushes = 0;
        writer.AddDocument(Document(0, "old"));
        using (writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point != WriterSyncPoint.PhysicalFlushStarted)
                return;
            if (Interlocked.Increment(ref flushes) > 1)
            {
                laterStarted.Set();
                release.Wait(TimeSpan.FromMinutes(1));
                return;
            }

            var later = new Thread(() => writer.AddDocuments([Document(1, "new"), Document(2, "new")]));
            later.Start();
            laterStarted.Wait(s_limit);
        }))
        {
            try
            {
                await Task.Run(() => Run(writer, operation), TestContext.Current.CancellationToken).WaitAsync(s_limit, TestContext.Current.CancellationToken);
                Assert.True(laterStarted.IsSet);
                Assert.False(release.IsSet);
            }
            finally
            {
                release.Set();
            }
        }

        if (operation == "prepare")
            writer.Commit();
        writer.Commit();
        Assert.Equal((1, 2), Count(directory));
    }

    [Fact(DisplayName = "Flush Wait: A delete made during a refresh does not reach documents imported after it")]
    public void ImportDuringRefresh_KeepsItsDocuments()
    {
        using var source = NewDirectory();
        using (var other = new IndexWriter(source, new IndexWriterConfig()))
        {
            other.AddDocument(Document(0, "new"));
            other.Commit();
        }

        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        writer.AddDocument(Document(0, "old"));
        var import = new Thread(() => writer.AddIndexes(source)) { IsBackground = true };
        using (DuringTheNextFlush(writer, () =>
        {
            writer.DeleteDocuments(new TermQuery("id", "0"));
            import.Start();
            // It has to wait for the refresh. If it did not, it would end here.
            import.Join(TimeSpan.FromSeconds(1));
        }))
        {
            using var view = new IndexSearcher(directory, writer.GetNrtSegments());
            Assert.Equal((1, 0), Count(view));
        }

        Assert.True(import.Join(s_limit));
        writer.Commit();
        Assert.Equal((0, 1), Count(directory));
    }

    [Theory(DisplayName = "Flush Wait: Nothing is committed when the writer fails during the wait")]
    [InlineData("commit")]
    [InlineData("prepare")]
    [InlineData("refresh")]
    [InlineData("snapshot")]
    public void FailureDuringTheWait_CommitsNothing(string operation)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Document(0, "old"));
            writer.Commit();
            writer.AddDocument(Document(1, "old"));
            using (DuringTheNextFlush(writer, () => writer.MarkIndexingFailed(new IOException("The disk is full."))))
                Assert.Throws<IOException>(() => Run(writer, operation));
        }

        Assert.Equal((1, 0), Count(directory));
    }

    [Theory(DisplayName = "Flush Wait: Documents added during a commit do not pile up unwritten")]
    [InlineData("add")]
    [InlineData("update")]
    [InlineData("updates")]
    [InlineData("block")]
    public void DocumentsDuringCommit_DoNotPileUp(string kind)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MaxBufferedDocs = 1,
            MaxConcurrentFlushes = 1,
            MergePolicy = NoMergePolicy.Instance,
        });
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        using (BlockFlushes(writer, started, release))
        {
            writer.AddDocument(Document(0, "old"));
            Assert.True(started.Wait(s_limit, TestContext.Current.CancellationToken));
            var commit = new Thread(writer.Commit) { IsBackground = true };
            commit.Start();
            Assert.True(SpinWait.SpinUntil(() => (commit.ThreadState & ThreadState.WaitSleepJoin) != 0, s_limit));

            var add = new Thread(() =>
            {
                for (int id = 1; id < 200; id++)
                {
                    string term = id.ToString(CultureInfo.InvariantCulture);
                    switch (kind)
                    {
                        case "add": writer.AddDocument(Document(id, "old")); break;
                        case "update": writer.UpdateDocument("id", term, Document(id, "old")); break;
                        case "updates": writer.UpdateDocuments("id", [(term, Document(id, "old"))]); break;
                        default: writer.AddDocumentBlock([Document(id++, "old"), Document(id, "old")]); break;
                    }
                }
            }) { IsBackground = true };
            add.Start();
            // Nothing is written until the release below, so it either waits here for good or adds all of them.
            Assert.False(add.Join(TimeSpan.FromSeconds(1)));
            Assert.Equal(2, writer.FlushCoordinator.PendingCount);
            release.Set();
            Assert.True(commit.Join(s_limit));
            Assert.True(add.Join(s_limit));
        }

        writer.Commit();
        Assert.Equal((kind == "block" ? 201 : 200, 0), Count(directory, 300));
    }

    [Theory(DisplayName = "Flush Wait: While threads update, every commit and refresh has each document once and none goes back")]
    [InlineData(40, 1)]
    [InlineData(40, 3)]
    [InlineData(10_000, 1)]
    public void ConcurrentUpdates_AreWhole(int maxBufferedDocs, int maxConcurrentFlushes)
    {
        const int threads = 3, perThread = 17, updates = 3_000;
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DurableCommits = false,
            MaxBufferedDocs = maxBufferedDocs,
            MaxConcurrentFlushes = maxConcurrentFlushes,
            MergePolicy = new TieredMergePolicy(4),
        });
        for (int id = 0; id < threads * perThread; id++)
            writer.AddDocument(Document(id, "0"));
        writer.Commit();

        bool stop = false;
        var updating = Enumerable.Range(0, threads).Select(thread => Task.Factory.StartNew(() =>
        {
            // Each thread has its own documents, so their versions only go up.
            for (int version = 1; version <= updates && !Volatile.Read(ref stop); version++)
            {
                int id = thread * perThread + version % perThread;
                writer.UpdateDocument("id", id.ToString(CultureInfo.InvariantCulture), Document(id, version.ToString(CultureInfo.InvariantCulture)));
            }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        int[] seen = new int[threads * perThread];
        try
        {
            for (int round = 0; round < 8 || !updating.All(static task => task.IsCompleted); round++)
            {
                if (round % 4 == 3)
                {
                    using var view = new IndexSearcher(directory, writer.GetNrtSegments());
                    Check(view);
                    continue;
                }

                if (round % 4 == 2)
                    writer.PrepareCommit();
                writer.Commit();
                using var searcher = new IndexSearcher(directory);
                Check(searcher);
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            Task.WaitAll(updating, CancellationToken.None);
        }

        writer.Commit();
        using (var last = new IndexSearcher(directory))
            Check(last);
        Assert.All(seen, static version => Assert.InRange(version, updates - perThread + 1, updates));

        void Check(IndexSearcher searcher)
        {
            var states = Text(searcher, 1_000).Split(' ').Select(static pair => pair.Split('=')).ToList();
            Assert.Equal(seen.Length, states.Select(static state => state[0]).Distinct().Count());
            Assert.Equal(seen.Length, states.Count);
            foreach (string[] state in states)
            {
                int id = int.Parse(state[0], CultureInfo.InvariantCulture), version = int.Parse(state[1], CultureInfo.InvariantCulture);
                Assert.InRange(version, seen[id], int.MaxValue);
                seen[id] = version;
            }
        }
    }

    private MMapDirectory NewDirectory() => new(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N")));

    private static void Run(IndexWriter writer, string operation)
    {
        switch (operation)
        {
            case "commit": writer.Commit(); break;
            case "prepare": writer.PrepareCommit(); break;
            case "refresh": writer.GetNrtSegments(); break;
            default: writer.ReleaseSnapshot(writer.CreateSnapshot()); break;
        }
    }

    private static IDisposable BlockFlushes(IndexWriter writer, ManualResetEventSlim started, ManualResetEventSlim release)
        => writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point != WriterSyncPoint.PhysicalFlushStarted)
                return;
            started.Set();
            release.Wait(TimeSpan.FromMinutes(2));
        });

    /// <summary>Runs <paramref name="action"/> on another thread while the next flush runs, and lets the flush wait for it.</summary>
    private static IDisposable DuringTheNextFlush(IndexWriter writer, Action action)
    {
        int left = 1;
        return writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point != WriterSyncPoint.PhysicalFlushStarted || Interlocked.Exchange(ref left, 0) == 0)
                return;
            Exception? failure = null;
            var other = new Thread(() =>
            {
                try { action(); }
                catch (Exception exception) { failure = exception; }
            }) { IsBackground = true };
            other.Start();
            if (!other.Join(s_limit))
                throw new TimeoutException("The change waited for the flush.");
            if (failure is not null)
                throw new InvalidOperationException("The change failed.", failure);
        });
    }

    /// <summary>Fails the first write of a file with deleted documents.</summary>
    private sealed class FailingDeletionFile : IFileOperationObserver, IDisposable
    {
        private readonly IDisposable _registration;

        internal FailingDeletionFile(string path) => _registration = FileOperationInterception.Register(path, this);

        internal bool Failed { get; private set; }

        void IFileOperationObserver.Before(FileOperation operation, string path)
        {
            if (Failed || !Path.GetFileName(path).Contains(".del", StringComparison.Ordinal))
                return;
            Failed = true;
            throw new IOException("The disk is full.");
        }

        void IFileOperationObserver.Completed(FileOperation operation, string path, string? source) { }

        void IFileOperationObserver.ReportFailure(Exception exception) { }

        IEnumerable<string> IFileOperationObserver.Enumerate(string path, IEnumerable<string> entries) => entries;

        Stream IFileOperationObserver.Wrap(string path, FileStream stream) => stream;

        public void Dispose() => _registration.Dispose();
    }

    private static (int Old, int New) Count(MMapDirectory directory, int limit = 20)
    {
        using var searcher = new IndexSearcher(directory);
        return Count(searcher, limit);
    }

    private static (int Old, int New) Count(IndexSearcher searcher) => Count(searcher, 20);

    private static (int Old, int New) Count(IndexSearcher searcher, int limit)
        => (searcher.Search(new TermQuery("state", "old"), limit).TotalHits, searcher.Search(new TermQuery("state", "new"), limit).TotalHits);

    private static string Text(SortedDictionary<int, int> state) => string.Join(' ', state.Select(static pair => $"{pair.Key}={pair.Value}"));

    private static string Text(IndexSearcher searcher) => Text(searcher, 100);

    private static string Text(IndexSearcher searcher, int count)
        => string.Join(' ', searcher.Search(new MatchAllDocsQuery(), count).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId))
            .Select(static fields => $"{fields["id"][0]}={fields["state"][0]}").Order(StringComparer.Ordinal));

    private static LeanDocument Document(int id, string state)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture)));
        document.Add(new StringField("state", state));
        return document;
    }
}
