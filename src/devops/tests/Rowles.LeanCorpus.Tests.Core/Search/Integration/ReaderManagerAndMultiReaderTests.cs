using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class ReaderManagerAndMultiReaderTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "lc-composition-");

    public ReaderManagerAndMultiReaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    [Fact]
    public void ReaderManagerRetiresReadersAfterTheLastLease()
    {
        int generation = 0;
        using var manager = new ReaderManager<TestReader>(
            () => new TestReader(0),
            current => Volatile.Read(ref generation) > current.Generation
                ? new TestReader(Volatile.Read(ref generation))
                : null,
            TimeSpan.FromHours(1));

        using var first = manager.AcquireLease();
        var firstReader = first.Reader;
        generation = 1;
        Assert.True(manager.MaybeRefresh());
        Assert.False(firstReader.Disposed);
        Assert.Equal(1, manager.GetDiagnostics().ActiveReaders);
        first.Dispose();
        Assert.True(firstReader.Disposed);
        Assert.Equal(1, manager.GetDiagnostics().Refreshes);
    }

    [Fact]
    public void ReaderManagerRecordsRefreshFailuresAndKeepsCurrentReader()
    {
        var failure = new InvalidDataException("broken reader");
        using var manager = new ReaderManager<TestReader>(
            () => new TestReader(0),
            _ => throw failure,
            TimeSpan.FromHours(1));
        Exception? reported = null;
        manager.RefreshFailed += (_, args) => reported = args.Exception;

        Assert.False(manager.MaybeRefresh());
        Assert.Same(failure, manager.LastRefreshError);
        Assert.Same(failure, reported);
        using var lease = manager.AcquireLease();
        Assert.Equal(0, lease.Reader.Generation);
    }

    [Fact(DisplayName = "Reader manager: A failed refresh is reported while other threads can use the manager")]
    public void RefreshFailed_IsRaisedWithoutALock()
    {
        using var manager = new ReaderManager<TestReader>(
            () => new TestReader(0), _ => throw new InvalidDataException("broken reader"), TimeSpan.FromHours(1));
        int reports = 0;
        bool free = false;
        manager.RefreshFailed += (_, _) =>
        {
            if (Interlocked.Increment(ref reports) != 1)
                return;
            var other = new Thread(() => manager.MaybeRefresh()) { IsBackground = true };
            other.Start();
            free = other.Join(TimeSpan.FromSeconds(10));
        };

        Assert.False(manager.MaybeRefresh());
        Assert.True(free, "The event was raised under the refresh lock.");
        Assert.Equal(2, reports);
    }

    [Fact(DisplayName = "Reader manager: A reader that fails to close is reported and does not stop refreshes")]
    public void ReaderThatFailsToClose_IsReported()
    {
        var failure = new IOException("cannot close");
        int generation = 0;
        using var manager = new ReaderManager<FailingReader>(
            () => new FailingReader(failure), _ => new FailingReader(null), TimeSpan.FromHours(1));
        manager.RefreshFailed += (_, args) => generation += ReferenceEquals(args.Exception, failure) ? 1 : 100;

        Assert.True(manager.MaybeRefresh());
        Assert.Equal(1, generation);
        Assert.Same(failure, manager.LastRefreshError);
        Assert.Equal(1, manager.GetDiagnostics().ActiveReaders);
        Assert.True(manager.MaybeRefresh());
        Assert.Equal(2, manager.GetDiagnostics().Refreshes);
    }

    [Fact(DisplayName = "Reader manager: Several failures of one closing reader are reported and do not stop refreshes")]
    public void ReaderThatFailsToCloseInSeveralWays_IsReported()
    {
        var failure = new AggregateException(new IOException("cannot close"), new UnauthorizedAccessException("cannot delete"));
        using var manager = new ReaderManager<FailingReader>(
            () => new FailingReader(failure), _ => new FailingReader(null), TimeSpan.FromHours(1));

        Assert.True(manager.MaybeRefresh());
        Assert.Same(failure, manager.LastRefreshError);
        Assert.True(manager.MaybeRefresh());
        Assert.Equal(2, manager.GetDiagnostics().Refreshes);
    }

    [Fact(DisplayName = "Reader manager: The background loop reports any failure and goes on")]
    public void BackgroundLoop_AfterAnyFailure_GoesOn()
    {
        int attempts = 0;
        using var refreshed = new ManualResetEventSlim();
        using var manager = new ReaderManager<TestReader>(
            () => new TestReader(0),
            _ => Interlocked.Increment(ref attempts) switch
            {
                1 => throw new AggregateException(new IOException("cannot open")),
                2 => throw new NotSupportedException("not a kind of failure the manager knows"),
                _ => new TestReader(1)
            },
            TimeSpan.FromMilliseconds(5));

        Assert.True(SpinWait.SpinUntil(() => manager.GetDiagnostics().Refreshes > 0, TimeSpan.FromSeconds(20)));
        Assert.True(manager.IsRefreshing);
        Assert.Equal(2, manager.GetDiagnostics().RefreshFailures);
        Assert.IsType<NotSupportedException>(manager.LastRefreshError);
    }

    [Theory(DisplayName = "Reader manager: A very long refresh interval keeps the background loop")]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(10_000_000)]
    public void LongRefreshInterval_KeepsTheBackgroundLoop(int days)
    {
        // The loop runs on this thread up to its first wait, so a refused wait has ended it already.
        var manager = new ReaderManager<TestReader>(
            () => new TestReader(0), _ => null, TimeSpan.FromDays(days), new InlineTaskScheduler());
        Assert.True(manager.IsRefreshing);
        manager.Dispose();
        Assert.True(SpinWait.SpinUntil(() => !manager.IsRefreshing, TimeSpan.FromSeconds(20)));
    }

    [Fact(DisplayName = "Reader manager: A matching reader is found while refreshes replace it")]
    public void TryAcquire_FindsAReaderDuringRefreshes()
    {
        int generation = 0;
        using var manager = new ReaderManager<TestReader>(
            () => new TestReader(0), _ => new TestReader(Interlocked.Increment(ref generation)), TimeSpan.FromHours(1));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var refreshes = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
                manager.MaybeRefresh();
        }) { IsBackground = true };
        refreshes.Start();

        int missed = 0;
        while (!stop.IsCancellationRequested)
        {
            if (manager.TryAcquire(static _ => true, out var lease))
                lease.Dispose();
            else
                missed++;
        }

        refreshes.Join();
        Assert.Equal(0, missed);
    }

    private sealed class InlineTaskScheduler : TaskScheduler
    {
        protected override IEnumerable<Task>? GetScheduledTasks() => null;
        protected override void QueueTask(Task task) => TryExecuteTask(task);
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => TryExecuteTask(task);
    }

    private sealed class FailingReader(Exception? failure) : IDisposable
    {
        public void Dispose()
        {
            if (failure is not null)
                throw failure;
        }
    }

    [Fact]
    public void ReaderManagerCanLeaseARetiredReaderWhileItIsStillRetained()
    {
        int generation = 0;
        using var manager = new ReaderManager<TestReader>(
            () => new TestReader(0),
            current => Volatile.Read(ref generation) > current.Generation
                ? new TestReader(Volatile.Read(ref generation))
                : null,
            TimeSpan.FromHours(1));

        using var original = manager.AcquireLease();
        generation = 1;
        Assert.True(manager.MaybeRefresh());

        Assert.True(manager.TryAcquire(
            reader => reader.Generation == 0,
            out var retained));
        using (retained)
            Assert.Same(original.Reader, retained.Reader);

        original.Dispose();
        Assert.False(manager.TryAcquire(reader => reader.Generation == 0, out _));
    }

    [Fact(Timeout = 30_000)]
    public async Task ReaderManagerDisposesBeforeAQueuedRefreshLoopStarts()
    {
        var scheduler = new QueuedTaskScheduler();
        var reader = new TestReader(0);
        int refreshes = 0;
        var manager = new ReaderManager<TestReader>(
            () => reader,
            _ => { Interlocked.Increment(ref refreshes); return null; },
            TimeSpan.FromMilliseconds(1),
            scheduler);
        var dispose = Task.Factory.StartNew(manager.Dispose,
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            // Shutdown must not need a worker to start the queued background loop.
            await dispose.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(reader.Disposed);
            Assert.Equal(0, Volatile.Read(ref refreshes));
            Assert.Throws<ObjectDisposedException>(() => manager.Acquire());
        }
        finally
        {
            // Also execute the queued delegate after shutdown to check that it can exit
            // without accessing a disposed cancellation source or opening another reader.
            await scheduler.RunQueuedAsync();
            await dispose;
        }
        Assert.Equal(0, Volatile.Read(ref refreshes));
    }

    [Fact(Timeout = 30_000)]
    public async Task ReaderManagerDisposalWaitsForAnExecutingRefresh()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new TestReader(0);
        var replacement = new TestReader(1);
        var manager = new ReaderManager<TestReader>(
            () => reader,
            _ =>
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
                return replacement;
            },
            TimeSpan.FromMilliseconds(1));
        Task? dispose = null;

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            dispose = Task.Factory.StartNew(manager.Dispose,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await WaitUntilClosing().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.False(dispose.IsCompleted);
            Assert.False(reader.Disposed);
            Assert.False(replacement.Disposed);
            release.TrySetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(reader.Disposed);
            Assert.True(replacement.Disposed);
        }
        finally
        {
            release.TrySetResult();
            if (dispose is not null)
                await dispose;
            manager.Dispose();
        }

        async Task WaitUntilClosing()
        {
            while (true)
            {
                try { using var lease = manager.AcquireLease(); }
                catch (ObjectDisposedException) { return; }
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }
        }
    }

    [Theory(DisplayName = "Reader manager: Disposal returns only after a refresh in progress has closed its reader")]
    [InlineData(false)]
    [InlineData(true)]
    public void Disposal_WaitsForAReaderThatARefreshCloses(bool published)
    {
        using var refreshing = new ManualResetEventSlim();
        using var closing = new ManualResetEventSlim();
        using var mayClose = new ManualResetEventSlim();
        ReaderManager<SlowReader>? manager = null;
        // A refresh that publishes closes the old reader. One that is overtaken by disposal closes the new one.
        SlowReader old = new(published ? Close : null), replacement = new(published ? null : Close);
        manager = new ReaderManager<SlowReader>(() => old, _ =>
        {
            refreshing.Set();
            if (!published)
            {
                while (!IsClosing(manager!))
                    Thread.Yield();
            }
            return replacement;
        }, TimeSpan.FromHours(1));
        var refresh = new Thread(() => manager.MaybeRefresh()) { IsBackground = true };
        refresh.Start();
        Assert.True(refreshing.Wait(TimeSpan.FromSeconds(10)));
        if (published)
            Assert.True(closing.Wait(TimeSpan.FromSeconds(10)));

        var dispose = new Thread(manager.Dispose) { IsBackground = true };
        dispose.Start();
        Assert.True(closing.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(dispose.Join(200), "Disposal returned while a reader was still open.");
        mayClose.Set();

        Assert.True(dispose.Join(TimeSpan.FromSeconds(10)));
        Assert.True(old.Closed);
        Assert.True(replacement.Closed);
        Assert.True(refresh.Join(TimeSpan.FromSeconds(10)));

        void Close()
        {
            closing.Set();
            mayClose.Wait(TimeSpan.FromSeconds(10));
        }

        static bool IsClosing(ReaderManager<SlowReader> manager)
        {
            try { manager.AcquireLease().Dispose(); }
            catch (ObjectDisposedException) { return true; }
            return false;
        }
    }

    [Theory(DisplayName = "Reader manager: A refresh or a closing reader may dispose the manager")]
    [InlineData(false)]
    [InlineData(true)]
    public void Disposal_FromInsideARefresh_ClosesEverything(bool whileClosing)
    {
        ReaderManager<SlowReader>? manager = null;
        SlowReader old = new(whileClosing ? () => manager!.Dispose() : null), replacement = new(null);
        manager = new ReaderManager<SlowReader>(() => old, _ =>
        {
            if (!whileClosing)
                manager!.Dispose();
            return replacement;
        }, TimeSpan.FromHours(1));
        var refresh = new Thread(() => manager.MaybeRefresh()) { IsBackground = true };
        refresh.Start();

        Assert.True(refresh.Join(TimeSpan.FromSeconds(10)), "The manager waits for itself.");
        Assert.True(old.Closed);
        Assert.True(replacement.Closed);
    }

    private sealed class SlowReader(Action? beforeClosing) : IDisposable
    {
        private volatile bool _closed;
        public bool Closed => _closed;

        public void Dispose()
        {
            beforeClosing?.Invoke();
            _closed = true;
        }
    }

    [Fact]
    public void MultiReaderUsesStableGlobalIdsAndUnionResults()
    {
        var firstPath = CreateIndex("first", ["common first"]);
        var secondPath = CreateIndex("second", ["common second", "other second"]);
        using var firstDirectory = new MMapDirectory(firstPath);
        using var secondDirectory = new MMapDirectory(secondPath);
        using var reader = new MultiReader([firstDirectory, secondDirectory]);

        var results = reader.Search(new TermQuery("body", "common"), 10, SortField.DocId);

        Assert.Equal(2, results.TotalHits);
        Assert.Equal([0, 1], results.ScoreDocs.Select(static hit => hit.DocId).ToArray());
        Assert.Equal(2, reader.CommitGenerations.Count);
    }

    [Fact]
    public void MultiReaderMergesFacetCountsWithoutLocalOrdinalLeakage()
    {
        var firstPath = CreateIndex("facet-first", ["common first"], tags: ["beta"]);
        var secondPath = CreateIndex("facet-second", ["common second", "common third"], tags: ["beta", "alpha"]);
        using var firstDirectory = new MMapDirectory(firstPath);
        using var secondDirectory = new MMapDirectory(secondPath);
        using var reader = new MultiReader([firstDirectory, secondDirectory]);

        var (_, facets) = reader.SearchWithFacets(new TermQuery("body", "common"), 10, ["tag"]);
        var facet = Assert.Single(facets);

        Assert.Equal([("beta", 2), ("alpha", 1)], facet.Buckets.Select(static bucket => (bucket.Value, bucket.Count)).ToArray());
    }

    [Fact]
    public void MultiReaderKeepsAnOldCompositionStableAcrossLaterCommits()
    {
        var firstPath = CreateIndex("stable", ["before"]);
        var secondPath = CreateIndex("stable-second", ["before second"]);
        using var firstDirectory = new MMapDirectory(firstPath);
        using var secondDirectory = new MMapDirectory(secondPath);
        using var oldReader = new MultiReader([firstDirectory, secondDirectory]);

        using (var writer = new IndexWriter(firstDirectory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            writer.AddDocument(CreateDocument("after"));
            writer.Commit();
        }

        Assert.Equal(0, oldReader.Search(new TermQuery("body", "after"), 10).TotalHits);
        using var newReader = new MultiReader([firstDirectory, secondDirectory]);
        Assert.Equal(1, newReader.Search(new TermQuery("body", "after"), 10).TotalHits);
    }

    [Fact]
    public void MultiReaderSupportsFieldSortAndContinuation()
    {
        var firstPath = CreateIndex("sort-first", ["common"], [30]);
        var secondPath = CreateIndex("sort-second", ["common", "common"], [10, 20]);
        using var firstDirectory = new MMapDirectory(firstPath);
        using var secondDirectory = new MMapDirectory(secondPath);
        using var reader = new MultiReader([firstDirectory, secondDirectory]);
        var sort = SortField.Numeric("number");

        var first = reader.Search(new TermQuery("body", "common"), 2, sort);
        var second = reader.SearchAfter(first.ScoreDocs[^1], new TermQuery("body", "common"), 2, sort);

        Assert.Equal([1, 2], first.ScoreDocs.Select(static hit => hit.DocId).ToArray());
        Assert.Equal([0], second.ScoreDocs.Select(static hit => hit.DocId).ToArray());
    }

    [Fact]
    public void MultiReaderSupportsDocumentIdContinuationAcrossComponents()
    {
        var firstPath = CreateIndex("docid-first", ["common"]);
        var secondPath = CreateIndex("docid-second", ["common", "common"]);
        using var firstDirectory = new MMapDirectory(firstPath);
        using var secondDirectory = new MMapDirectory(secondPath);
        using var reader = new MultiReader([firstDirectory, secondDirectory]);

        var first = reader.Search(new TermQuery("body", "common"), 2, SortField.DocId);
        var second = reader.SearchAfter(first.ScoreDocs[^1], new TermQuery("body", "common"), 2, SortField.DocId);

        Assert.Equal([0, 1], first.ScoreDocs.Select(static hit => hit.DocId).ToArray());
        Assert.Equal([2], second.ScoreDocs.Select(static hit => hit.DocId).ToArray());
    }

    [Fact]
    public void OrdinalMapUsesStableTermOrderAcrossComponentReaders()
    {
        var firstPath = CreateIndex("ordinal-first", ["common"], tags: ["alpha"]);
        var secondPath = CreateIndex("ordinal-second", ["common"], tags: ["beta"]);
        using var firstDirectory = new MMapDirectory(firstPath);
        using var secondDirectory = new MMapDirectory(secondPath);
        using var reader = new MultiReader([firstDirectory, secondDirectory]);

        var map = reader.GetOrdinalMap("tag");

        Assert.Equal(["alpha", "beta"], map.Terms);
        Assert.Equal(0, map.GetGlobalOrdinal(0, 0));
        Assert.Equal(1, map.GetGlobalOrdinal(1, 0));
        Assert.True(map.TryGetGlobalOrdinal(1, "beta", out int betaOrdinal));
        Assert.Equal(1, betaOrdinal);
    }

    [Fact]
    public void OrdinalMapIgnoresMissingSortedValuesButKeepsExplicitEmptyTerms()
    {
        var firstPath = CreateIndex("ordinal-missing-first", ["common", "common"], tags: [null, "alpha"]);
        var secondPath = CreateIndex("ordinal-empty-second", ["common"], tags: [""]);
        using var firstDirectory = new MMapDirectory(firstPath);
        using var secondDirectory = new MMapDirectory(secondPath);
        using var reader = new MultiReader([firstDirectory, secondDirectory]);

        var map = reader.GetOrdinalMap("tag");

        Assert.Equal(["", "alpha"], map.Terms);
        Assert.False(map.TryGetGlobalOrdinal(0, "", out _));
        Assert.True(map.TryGetGlobalOrdinal(1, "", out int emptyOrdinal));
        Assert.Equal(0, emptyOrdinal);
        Assert.True(map.TryGetGlobalOrdinal(0, "alpha", out int alphaOrdinal));
        Assert.Equal(1, alphaOrdinal);
    }

    private string CreateIndex(string name, string[] bodies, double[]? numbers = null, string?[]? tags = null)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });
        for (int i = 0; i < bodies.Length; i++)
        {
            var document = CreateDocument(bodies[i]);
            if (numbers is not null)
                document.Add(new NumericField("number", numbers[i], stored: true));
            if (tags?[i] is { } tag)
                document.Add(new StringField("tag", tag));
            writer.AddDocument(document);
        }
        writer.Commit();
        return path;
    }

    private static LeanDocument CreateDocument(string body)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", body));
        return document;
    }

    private sealed class TestReader(int generation) : IDisposable
    {
        public int Generation { get; } = generation;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class QueuedTaskScheduler : TaskScheduler
    {
        private readonly List<Task> _tasks = [];

        protected override IEnumerable<Task> GetScheduledTasks() => _tasks.ToArray();
        protected override void QueueTask(Task task) => _tasks.Add(task);
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        internal Task RunQueuedAsync()
        {
            var tasks = _tasks.ToArray();
            foreach (var task in tasks)
                TryExecuteTask(task);
            _tasks.Clear();
            return Task.WhenAll(tasks.Cast<Task<Task>>().Select(static task => task.Unwrap()));
        }
    }
}
