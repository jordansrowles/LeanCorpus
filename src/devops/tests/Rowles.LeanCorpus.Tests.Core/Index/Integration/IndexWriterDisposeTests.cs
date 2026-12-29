using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using System.Diagnostics;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Regression tests for H12: IndexWriter.Dispose must drain in-flight
/// concurrent AddDocument callers before tearing down the semaphore.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexWriterDisposeTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public IndexWriterDisposeTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact(DisplayName = "Dispose: During Concurrent Add Document No Object Disposed Race", Timeout = 30_000)]
    public async Task Dispose_DuringConcurrentAddDocument_NoObjectDisposedRace()
    {
        var dir = SubDir("dispose_concurrent_add_barrier");
        const int producerCount = 4;
        using var entered = new CountdownEvent(producerCount);
        using var release = new ManualResetEventSlim();
        var analyser = new BlockingDisposeAnalyser(entered, release);
        var config = new IndexWriterConfig
        {
            IndexingConcurrency = producerCount,
            MaxBufferedDocs = 10_000,
            MaxQueuedDocs = 0,
            DefaultAnalyser = analyser
        };
        var writer = new IndexWriter(new MMapDirectory(dir), config);
        var exceptions = new List<Exception>();
        var tasks = new Task[producerCount];

        // Producers block inside analysis on purpose, so they run on dedicated threads rather
        // than holding thread-pool workers that disposal and parallel tests also need.
        for (int t = 0; t < producerCount; t++)
        {
            int producer = t;
            tasks[t] = Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        var doc = new LeanDocument();
                        doc.Add(new TextField("body", $"producer-{producer}"));
                        writer.AddDocument(doc);
                    }
                    catch (Exception ex)
                    {
                        lock (exceptions)
                            exceptions.Add(ex);
                    }
                },
                TestContext.Current.CancellationToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        Task? disposeTask = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "All admitted producers did not reach analysis.");

            disposeTask = Task.Factory.StartNew(
                writer.Dispose,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(
                SpinWait.SpinUntil(() => writer.IsClosing, TimeSpan.FromSeconds(5)),
                "Writer disposal did not begin.");
            Assert.False(disposeTask.IsCompleted, "Dispose completed while admitted analysers were blocked.");

            var rejectedDocument = new LeanDocument();
            rejectedDocument.Add(new TextField("body", "rejected"));
            Assert.Throws<ObjectDisposedException>(() => writer.AddDocument(rejectedDocument));

            release.Set();
            await Task.WhenAll(tasks).WaitAsync(TestContext.Current.CancellationToken);
            await disposeTask.WaitAsync(TestContext.Current.CancellationToken);

            lock (exceptions)
                Assert.Empty(exceptions);
            Assert.False(File.Exists(Path.Combine(dir, "write.lock")));
        }
        finally
        {
            release.Set();
            await Task.WhenAll(tasks).WaitAsync(TestContext.Current.CancellationToken);
            if (disposeTask is not null)
                await disposeTask.WaitAsync(TestContext.Current.CancellationToken);
            else
                writer.Dispose();
        }
    }

    /// <summary>
    /// Verifies that a producer blocked on writer-owned backpressure observes shutdown,
    /// unwinds its indexing operation, and does not leave disposal waiting indefinitely.
    /// </summary>
    [Fact(DisplayName = "Dispose: Unblocks Producers Waiting For Backpressure", Timeout = 30_000)]
    public async Task Dispose_UnblocksProducerWaitingForBackpressure()
    {
        var dir = SubDir("dispose_backpressure_wait");
        var writer = new IndexWriter(
            new MMapDirectory(dir),
            new IndexWriterConfig { MaxQueuedDocs = 1, MaxBufferedDocs = 10_000, DurableCommits = false });
        var semaphore = writer.BackpressureSemaphoreForTests;
        Assert.NotNull(semaphore);
        Assert.True(semaphore!.Wait(0));

        var producer = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    var doc = new LeanDocument();
                    doc.Add(new TextField("body", "blocked by backpressure"));
                    writer.AddDocument(doc);
                    return (Exception?)null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        try
        {
            Assert.True(
                SpinWait.SpinUntil(
                    () => writer.InFlightIndexingOperationsForTests == 1 && !producer.IsCompleted,
                    TimeSpan.FromSeconds(5)),
                "The producer did not enter the blocked backpressure operation.");

            writer.Dispose();

            var exception = await producer.WaitAsync(TestContext.Current.CancellationToken);
            Assert.IsType<ObjectDisposedException>(exception);
            Assert.Equal(0, writer.InFlightIndexingOperationsForTests);
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// A writer that uses only synchronous indexing must not create an asynchronous
    /// consumer or wait for one during disposal.
    /// </summary>
    [Fact(DisplayName = "Dispose: Synchronous Writer Does Not Start Async Consumer")]
    public void Dispose_SynchronousWriter_DoesNotStartAsyncConsumer()
    {
        var dir = SubDir("dispose_sync_writer");
        var writer = new IndexWriter(
            new MMapDirectory(dir),
            new IndexWriterConfig { DurableCommits = false });

        try
        {
            Assert.False(writer.AsyncWriteConsumerStartedForTests);

            var doc = new LeanDocument();
            doc.Add(new TextField("body", "synchronous document"));
            writer.AddDocument(doc);

            Assert.False(writer.AsyncWriteConsumerStartedForTests);
            writer.Dispose();
            Assert.False(writer.AsyncWriteConsumerStartedForTests);
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// Disposal closes async input before draining indexing operations. A command
    /// already queued behind an active command must therefore finish with the writer
    /// shutdown signal rather than keep disposal waiting for an absent consumer.
    /// </summary>
    [Fact(DisplayName = "Dispose: Unblocks Queued Async Writer Commands", Timeout = 30_000)]
    public async Task Dispose_UnblocksQueuedAsyncWriterCommands()
    {
        var dir = SubDir("dispose_async_queue");
        var writer = new IndexWriter(
            new MMapDirectory(dir),
            new IndexWriterConfig { MaxBufferedDocs = 1, DurableCommits = false });

        Task? first = null;
        Task? second = null;
        Task? dispose = null;
        Exception? testFailure = null;
        try
        {
            // Holding every DWPT keeps the consumer inside its first indexing operation; adding a
            // document takes no writer-wide lock that the test could hold instead.
            var pool = writer.DwptPool!;
            foreach (var dwpt in pool)
                Monitor.Enter(dwpt);
            try
            {
                first = writer.AddDocumentAsync(CreateDocument("first")).AsTask();

                Assert.True(
                    SpinWait.SpinUntil(
                        () => writer.InFlightIndexingOperationsForTests == 2,
                        TimeSpan.FromSeconds(5)),
                    "The asynchronous consumer did not begin processing the first command.");

                second = writer.AddDocumentAsync(CreateDocument("second")).AsTask();
                Assert.True(
                    SpinWait.SpinUntil(
                        () => writer.InFlightIndexingOperationsForTests == 3,
                        TimeSpan.FromSeconds(5)),
                    "The second asynchronous command was not queued.");

                dispose = Task.Factory.StartNew(
                    writer.Dispose,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                Assert.True(
                    SpinWait.SpinUntil(() => writer.IsClosing, TimeSpan.FromSeconds(5)),
                    "Writer disposal did not begin.");
            }
            finally
            {
                for (int i = pool.Length - 1; i >= 0; i--)
                    Monitor.Exit(pool[i]);
            }

            await dispose.WaitAsync(TestContext.Current.CancellationToken);
            await first!.WaitAsync(TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => second!);
            Assert.Equal(0, writer.InFlightIndexingOperationsForTests);
        }
        catch (Exception exception)
        {
            testFailure = exception;
            throw;
        }
        finally
        {
            const int cleanupTimeoutSeconds = 5;
            TimeSpan cleanupTimeout = TimeSpan.FromSeconds(cleanupTimeoutSeconds);
            Exception? cleanupFailure = null;

            try
            {
                bool disposalFinished = WaitForTaskCompletion(dispose, cleanupTimeout);
                if (!disposalFinished || dispose is null || dispose.IsFaulted || dispose.IsCanceled)
                {
                    // The DWPT scope has ended before cleanup. This direct call is the
                    // final fallback if the scheduled disposal never ran or failed.
                    writer.Dispose();
                    if (dispose is not null && !WaitForTaskCompletion(dispose, cleanupTimeout))
                        cleanupFailure = new TimeoutException("The scheduled writer disposal did not finish during cleanup.");
                }
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }
            finally
            {
                if (!WaitForTaskCompletion(first, cleanupTimeout))
                    cleanupFailure ??= new TimeoutException("The first asynchronous writer command did not finish during cleanup.");
                if (!WaitForTaskCompletion(second, cleanupTimeout))
                    cleanupFailure ??= new TimeoutException("The second asynchronous writer command did not finish during cleanup.");
            }

            if (cleanupFailure is not null && testFailure is null)
                throw cleanupFailure;
        }
    }

    private static bool WaitForTaskCompletion(Task? task, TimeSpan timeout)
    {
        if (task is null)
            return true;

        try
        {
            _ = task.Wait(timeout);
        }
        catch (Exception)
        {
            // The task is still observed below. Cleanup must continue so the writer
            // cannot retain its lock after an assertion or cancellation failure.
        }

        return task.IsCompleted;
    }

    private static LeanDocument CreateDocument(string id)
    {
        var doc = new LeanDocument();
        doc.Add(new StringField("id", id));
        doc.Add(new TextField("body", "async lifecycle document"));
        return doc;
    }

    [Fact(DisplayName = "Dispose: idle async consumer exits during repeated reopen", Timeout = 30_000)]
    public async Task Dispose_IdleAsyncConsumer_RepeatedReopen()
    {
        string path = SubDir("dispose_idle_async_reopen");
        for (int i = 0; i < 10; i++)
        {
            using var directory = new MMapDirectory(path);
            using var writer = new IndexWriter(directory,
                new IndexWriterConfig { DurableCommits = false, MaxBufferedDocs = 3 },
                TimeSpan.FromSeconds(2));
            await writer.AddDocumentAsync(CreateDocument($"idle-{i}"), TestContext.Current.CancellationToken);
            writer.Commit();
            writer.Dispose();
            Assert.False(File.Exists(Path.Combine(path, "write.lock")));
        }
    }

    [Fact(DisplayName = "Dispose: consumer timeout retains resources until retry", Timeout = 30_000)]
    public async Task Dispose_ConsumerTimeout_RetainsWriteLockUntilRetry()
    {
        string path = SubDir("dispose_consumer_timeout");
        using var directory = new MMapDirectory(path);
        using var atExit = new ManualResetEventSlim();
        using var releaseExit = new ManualResetEventSlim();
        var writer = new IndexWriter(directory,
            new IndexWriterConfig { DurableCommits = false }, TimeSpan.FromMilliseconds(100),
            beforeAsyncConsumerExit: () =>
            {
                atExit.Set();
                releaseExit.Wait();
            });
        try
        {
            await writer.AddDocumentAsync(CreateDocument("timeout"), TestContext.Current.CancellationToken);
            var failure = Assert.Throws<TimeoutException>(writer.Dispose);
            Assert.True(atExit.Wait(TimeSpan.FromSeconds(5)), "Consumer did not reach the exit barrier.");
            Assert.Contains("activeOperations=0", failure.Message, StringComparison.Ordinal);
            Assert.Contains("queuedCommands=0", failure.Message, StringComparison.Ordinal);
            Assert.Contains("channelCompleted=True", failure.Message, StringComparison.Ordinal);
            Assert.True(writer.IsClosing);
            Assert.NotNull(writer.BackpressureSemaphoreForTests);
            Assert.Throws<WriteLockException>(() => new IndexWriter(directory, new IndexWriterConfig()));
            Assert.Throws<ObjectDisposedException>(() => writer.AddDocument(CreateDocument("rejected")));

            releaseExit.Set();
            writer.Dispose();
            writer.Dispose();
            Assert.False(File.Exists(Path.Combine(path, "write.lock")));
            using var reopened = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = false });
        }
        finally
        {
            releaseExit.Set();
            writer.Dispose();
        }
    }

    /// <summary>
    /// Verifies the Dispose: Is Idempotent Never Throws scenario.
    /// </summary>
    [Fact(DisplayName = "Dispose: Is Idempotent Never Throws")]
    public void Dispose_IsIdempotent_NeverThrows()
    {
        var dir = SubDir("h12_idempotent");
        var writer = new IndexWriter(new MMapDirectory(dir), new IndexWriterConfig());
        writer.Dispose();
        writer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => writer.Commit());
    }

    /// <summary>
    /// Verifies that a timed-out disposal remains Closing until an active operation exits,
    /// then a later disposal releases the writer's resources exactly once.
    /// </summary>
    [Fact(DisplayName = "Dispose: In-flight indexing drain uses configured timeout")]
    public void Dispose_InFlightIndexingOperation_TimesOutThenRetriesTeardown()
    {
        var dir = SubDir("dispose_drain_timeout");
        var writer = new IndexWriter(
            new MMapDirectory(dir),
            new IndexWriterConfig { DurableCommits = false },
            TimeSpan.FromMilliseconds(50));
        writer.EnterIndexingOperation();
        bool operationHeld = true;

        try
        {
            var stopwatch = Stopwatch.StartNew();
            var failure = Assert.Throws<TimeoutException>(writer.Dispose);
            stopwatch.Stop();

            Assert.InRange(stopwatch.ElapsedMilliseconds, 25, 2_000);
            Assert.Contains("state=Closing", failure.Message, StringComparison.Ordinal);
            Assert.Contains("activeOperations=1", failure.Message, StringComparison.Ordinal);
            Assert.NotNull(writer.BackpressureSemaphoreForTests);

            var document = new LeanDocument();
            document.Add(new TextField("body", "writer must reject new work while closing"));
            Assert.True(writer.IsClosing);
            Assert.Throws<ObjectDisposedException>(() => writer.AddDocument(document));

            writer.ExitIndexingOperation();
            operationHeld = false;

            writer.Dispose();
            writer.Dispose();

            Assert.False(File.Exists(Path.Combine(dir, "write.lock")));
            using var reopened = new IndexWriter(
                new MMapDirectory(dir),
                new IndexWriterConfig { DurableCommits = false });
        }
        finally
        {
            if (operationHeld)
                writer.ExitIndexingOperation();
            writer.Dispose();
        }
    }

    [Fact(DisplayName = "Dispose: Concurrent Retries Finish And Leave A Later Writer Alone", Timeout = 30_000)]
    public async Task Dispose_ConcurrentRetries_FinishAndLeaveALaterWriterAlone()
    {
        var dir = SubDir("dispose_concurrent_retry");
        var writer = new IndexWriter(
            new MMapDirectory(dir),
            new IndexWriterConfig { DurableCommits = false },
            TimeSpan.FromMilliseconds(50));
        writer.EnterIndexingOperation();

        try
        {
            Assert.Throws<TimeoutException>(writer.Dispose);
            writer.ExitIndexingOperation();

            using var ready = new CountdownEvent(2);
            using var start = new ManualResetEventSlim();
            var first = Task.Factory.StartNew(() =>
            {
                ready.Signal();
                start.Wait(TestContext.Current.CancellationToken);
                writer.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var second = Task.Factory.StartNew(() =>
            {
                ready.Signal();
                start.Wait(TestContext.Current.CancellationToken);
                writer.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)), "Concurrent disposers did not reach the start barrier.");
            start.Set();
            await Task.WhenAll(first, second).WaitAsync(TestContext.Current.CancellationToken);

            Assert.False(File.Exists(Path.Combine(dir, "write.lock")));
            using var reopened = new IndexWriter(
                new MMapDirectory(dir),
                new IndexWriterConfig { DurableCommits = false });

            // The lock is now that of the new writer, and another call of the first one doesn't touch it.
            Assert.True(writer.DisposalCompleted);
            writer.Dispose();
            Assert.True(File.Exists(Path.Combine(dir, "write.lock")));
            reopened.AddDocument(new LeanDocument());
            reopened.Commit();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// Issue identified in Lucene.NET #1284
    /// Regression coverage for it in our base: a shutdown flush failure must not skip
    /// mandatory writer cleanup or leave the exclusive write lock held.
    /// </summary>
    [Fact(DisplayName = "Dispose: Flush Failure Releases Write Lock")]
    public void Dispose_PendingFlushFails_ReleasesWriteLockAndRethrowsFailure()
    {
        var path = SubDir("dispose_flush_failure");
        using var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            DurableCommits = false,
        });

        var dwpt = writer.DwptPool![0];
        string conflictingPath = Path.Combine(path, "seg_0.seg");
        Directory.CreateDirectory(conflictingPath);
        lock (dwpt)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "dispose failure"));
            dwpt.AddDocument(document);
            writer.FlushCoordinator.Submit(DwptFlushSnapshot.CaptureFrom(dwpt), commitGeneration: 0);
        }

        try
        {
            var failure = Record.Exception(() => writer.Dispose());
            Assert.True(failure is IOException or UnauthorizedAccessException,
                $"Expected a filesystem failure, got {failure?.GetType().FullName ?? "no exception"}.");
            // Windows reports only that access was denied, without the path.
            if (!OperatingSystem.IsWindows())
                Assert.Contains("seg_0.seg", failure!.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(conflictingPath, recursive: true);
        }

        Assert.False(File.Exists(Path.Combine(path, "write.lock")));
        using var reopened = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = false });
    }

    /// <summary>
    /// Verifies AddDocument rejects work after disposal.
    /// </summary>
    [Fact(DisplayName = "Add Document: After Dispose Throws Object Disposed Exception")]
    public void AddDocument_AfterDispose_ThrowsObjectDisposedException()
    {
        var dir = SubDir("h12_after_dispose");
        var writer = new IndexWriter(new MMapDirectory(dir), new IndexWriterConfig { IndexingConcurrency = 2 });
        writer.Dispose();

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "should not index"));

        Assert.Throws<ObjectDisposedException>(() => writer.AddDocument(doc));
    }

    /// <summary>
    /// Verifies the Commit: After Dispose Throws Object Disposed Exception scenario.
    /// </summary>
    [Fact(DisplayName = "Commit: After Dispose Throws Object Disposed Exception")]
    public void Commit_AfterDispose_ThrowsObjectDisposedException()
    {
        var dir = SubDir("commit_after_dispose");
        var writer = new IndexWriter(new MMapDirectory(dir), new IndexWriterConfig());
        writer.Dispose();

        Assert.Throws<ObjectDisposedException>(() => writer.Commit());
    }

    /// <summary>
    /// Verifies the Delete Documents: After Dispose Throws Object Disposed Exception scenario.
    /// </summary>
    [Fact(DisplayName = "Delete Documents: After Dispose Throws Object Disposed Exception")]
    public void DeleteDocuments_AfterDispose_ThrowsObjectDisposedException()
    {
        var dir = SubDir("delete_after_dispose");
        var writer = new IndexWriter(new MMapDirectory(dir), new IndexWriterConfig());
        writer.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
            writer.DeleteDocuments(new TermQuery("body", "anything")));
    }

    private sealed class BlockingDisposeAnalyser : IThreadLocalAnalyser
    {
        private readonly CountdownEvent _entered;
        private readonly ManualResetEventSlim _release;

        internal BlockingDisposeAnalyser(CountdownEvent entered, ManualResetEventSlim release)
        {
            _entered = entered;
            _release = release;
        }

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            _entered.Signal();
            if (!_release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The test did not release the admitted analyser.");
            sink.Add(input, 0, input.Length);
        }

        public IAnalyser CreateThreadLocalAnalyser() => new BlockingDisposeAnalyser(_entered, _release);
    }
}
