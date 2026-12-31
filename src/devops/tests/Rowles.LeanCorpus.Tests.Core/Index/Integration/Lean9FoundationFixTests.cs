using Rowles.LeanCorpus.Tests.Core.Fixtures;
using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Indexer.Postings;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class Lean9FoundationFixTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public Lean9FoundationFixTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(Timeout = 30_000)]
    public async Task DetachedFlush_ShutdownWaitsForTerminalOwnershipAndReleasesPendingBytes()
    {
        using var firstFlushEntered = new ManualResetEventSlim();
        using var releaseFirstFlush = new ManualResetEventSlim();
        int entered = 0;
        var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(DetachedFlush_ShutdownWaitsForTerminalOwnershipAndReleasesPendingBytes))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 2,
                MaxBufferedDocs = 1,
                MaxConcurrentFlushes = 1,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () =>
            {
                if (Interlocked.Increment(ref entered) == 1)
                {
                    firstFlushEntered.Set();
                    releaseFirstFlush.Wait(TestContext.Current.CancellationToken);
                }
            }
        };

        Task first = Task.Run(() => writer.AddDocument(Document("first", "alpha")), TestContext.Current.CancellationToken);
        Assert.True(firstFlushEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        long firstPending = Volatile.Read(ref writer.PendingFlushBytes);

        Task second = Task.Run(() => writer.AddDocument(Document("second", "beta")), TestContext.Current.CancellationToken);
        Assert.True(SpinWait.SpinUntil(
            () => Volatile.Read(ref writer.PendingFlushBytes) > firstPending,
            TimeSpan.FromSeconds(10)));

        Task dispose = Task.Run(writer.Dispose, TestContext.Current.CancellationToken);
        Assert.True(SpinWait.SpinUntil(() => writer.IsClosing, TimeSpan.FromSeconds(10)));
        Task pause = Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Same(pause, await Task.WhenAny(dispose, pause));
        releaseFirstFlush.Set();

        await Task.WhenAll(first, second, dispose).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref writer.PendingFlushBytes));
        Assert.Equal(2, Volatile.Read(ref entered));
    }

    [Fact(Timeout = 30_000)]
    public void CompletedPhysicalFlush_ReleasesSnapshotBeforePublication()
    {
        using var physicalCompleted = new ManualResetEventSlim();
        using var writer = new IndexWriter(
            new MMapDirectory(SubDir(nameof(CompletedPhysicalFlush_ReleasesSnapshotBeforePublication))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 1,
                MaxBufferedDocs = 1,
                RamBufferSizeMB = 1024,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushCompleted = physicalCompleted.Set
        };

        // A finished flush publishes itself when it gets the write lock, so hold that to look at it before.
        lock (writer.WriteLock)
        {
            writer.AddDocument(Document("completed", "retained"));
            Assert.True(physicalCompleted.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.True(SpinWait.SpinUntil(
                () => writer.FlushCoordinator.PendingCount == 1
                    && writer.FlushCoordinator.RetainedSnapshotCountForTests == 0
                    && Volatile.Read(ref writer.PendingFlushBytes) == 0,
                TimeSpan.FromSeconds(10)));
            while (writer.FlushCoordinator.WaitForPhysicalProgress())
            {
            }

            writer.FlushCoordinator.PublishCompletedPrefix();
        }

        Assert.Equal(0, writer.FlushCoordinator.PendingCount);
        Assert.Equal(0, writer.FlushCoordinator.RetainedSnapshotCountForTests);
        Assert.Single(writer.CommittedSegments);
    }

    [Fact(Timeout = 30_000)]
    public void FailedPhysicalFlush_ReleasesSnapshotBeforeFailedPublication()
    {
        using var physicalCompleted = new ManualResetEventSlim();
        var writer = new IndexWriter(
            new MMapDirectory(SubDir(nameof(FailedPhysicalFlush_ReleasesSnapshotBeforeFailedPublication))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 1,
                MaxBufferedDocs = 1,
                RamBufferSizeMB = 1024,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () => throw new IOException("injected snapshot ownership failure"),
            PhysicalFlushCompleted = physicalCompleted.Set
        };

        try
        {
            writer.AddDocument(Document("failed", "retained"));
            Assert.True(physicalCompleted.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.True(SpinWait.SpinUntil(
                () => writer.FlushCoordinator.PendingCount == 1
                    && writer.FlushCoordinator.RetainedSnapshotCountForTests == 0
                    && Volatile.Read(ref writer.PendingFlushBytes) == 0,
                TimeSpan.FromSeconds(10)));
            while (writer.FlushCoordinator.WaitForPhysicalProgress())
            {
            }

            lock (writer.WriteLock)
                Assert.Throws<IOException>(writer.FlushCoordinator.PublishCompletedPrefix);

            Assert.Equal(0, writer.FlushCoordinator.RetainedSnapshotCountForTests);
        }
        finally
        {
            try
            {
                writer.Dispose();
            }
            catch (IOException exception)
            {
                Assert.Equal("injected snapshot ownership failure", exception.Message);
            }
        }
    }

    [Fact]
    public async Task ConcurrentAsyncTokenRejection_RemainsRecoverableAndUnwrapped()
    {
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(ConcurrentAsyncTokenRejection_RemainsRecoverableAndUnwrapped))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 2,
                MaxTokensPerDocument = 2,
                TokenBudgetPolicy = TokenBudgetPolicy.Reject,
                MaxBufferedDocs = 100
            });

        await Assert.ThrowsAsync<TokenBudgetExceededException>(() => writer.AddDocumentsConcurrentAsync([
            Document("accepted", "one two"),
            Document("rejected", "one two three")
        ], TestContext.Current.CancellationToken).AsTask());

        writer.AddDocument(Document("after", "still usable"));
        writer.Commit();
    }

    [Fact]
    public void ConcurrentFatalFailure_IsUnwrappedAndPoisonsBeforeReconciliation()
    {
        // The first failure closes the writer to documents that have not started, so both must be under way before either fails.
        using var lowEntered = new ManualResetEventSlim();
        var owner = new StrongBox<IndexWriter>();
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(ConcurrentFatalFailure_IsUnwrappedAndPoisonsBeforeReconciliation))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 4,
                DefaultAnalyser = new ThrowingAnalyser(lowEntered, owner),
                MaxBufferedDocs = 100
            });
        owner.Value = writer;

        var failure = Assert.Throws<InvalidOperationException>(() => writer.AddDocumentsConcurrent([
            Document("one", "ordinary"),
            Document("fatal-low", "fatal-low"),
            Document("fatal-high", "fatal-high"),
            Document("two", "ordinary")
        ]));
        Assert.Equal("fatal-low", failure.Message);
        Assert.True(Volatile.Read(ref writer.ActiveDwptBytes) > 0);

        var poisoned = Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("after", "ordinary")));
        Assert.Same(failure, poisoned.InnerException);
    }

    [Fact(Timeout = 30_000)]
    public async Task ConcurrentFatalFailure_WaitsForAlreadyAdmittedProducerBeforeAbort()
    {
        using var ordinaryEntered = new ManualResetEventSlim();
        using var releaseOrdinary = new ManualResetEventSlim();
        using var fatalEntered = new ManualResetEventSlim();
        var owner = new StrongBox<IndexWriter>();
        var analyser = new BlockingFailureAnalyser(ordinaryEntered, releaseOrdinary, fatalEntered, owner);
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(ConcurrentFatalFailure_WaitsForAlreadyAdmittedProducerBeforeAbort))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 2,
                DefaultAnalyser = analyser,
                MaxBufferedDocs = 100
            });
        owner.Value = writer;
        Assert.Equal(2, writer.DwptPool!.Length);

        Task ordinary = StartBlockingProducer(() => writer.AddDocument(Document("ordinary", "ordinary")));
        await WaitForSignalAsync(ordinaryEntered, TestContext.Current.CancellationToken);

        Task fatal = StartBlockingProducer(() => writer.AddDocumentsConcurrent([Document("fatal", "fatal")]));
        await WaitForSignalAsync(fatalEntered, TestContext.Current.CancellationToken);

        bool admissionClosed = SpinWait.SpinUntil(
            () =>
            {
                try
                {
                    writer.ThrowIfIndexingFailed();
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            },
            TimeSpan.FromSeconds(10));
        Assert.True(admissionClosed, "Fatal concurrent failure did not close new indexing admission.");
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("late", "ordinary")));
        Task completed = await Task.WhenAny(fatal, Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        Assert.NotSame(fatal, completed);

        releaseOrdinary.Set();
        await ordinary.WaitAsync(TestContext.Current.CancellationToken);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fatal.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal("fatal", failure.Message);
    }

    [Fact(Timeout = 30_000)]
    public async Task OrdinaryFatalFailure_WaitsForAlreadyAdmittedProducerBeforeAbort()
    {
        using var ordinaryEntered = new ManualResetEventSlim();
        using var releaseOrdinary = new ManualResetEventSlim();
        using var fatalEntered = new ManualResetEventSlim();
        var owner = new StrongBox<IndexWriter>();
        var analyser = new BlockingFailureAnalyser(ordinaryEntered, releaseOrdinary, fatalEntered, owner);
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(OrdinaryFatalFailure_WaitsForAlreadyAdmittedProducerBeforeAbort))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 2,
                DefaultAnalyser = analyser,
                MaxBufferedDocs = 100
            });
        owner.Value = writer;
        Assert.Equal(2, writer.DwptPool!.Length);

        Task ordinary = StartBlockingProducer(() => writer.AddDocument(Document("ordinary", "ordinary")));
        await WaitForSignalAsync(ordinaryEntered, TestContext.Current.CancellationToken);

        Task fatal = StartBlockingProducer(() => writer.AddDocument(Document("fatal", "fatal")));
        await WaitForSignalAsync(fatalEntered, TestContext.Current.CancellationToken);

        bool admissionClosed = SpinWait.SpinUntil(
            () =>
            {
                try
                {
                    writer.ThrowIfIndexingFailed();
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            },
            TimeSpan.FromSeconds(10));
        Assert.True(admissionClosed, "Fatal ordinary failure did not close new indexing admission.");
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("late", "ordinary")));
        Task completed = await Task.WhenAny(fatal, Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        Assert.NotSame(fatal, completed);

        releaseOrdinary.Set();
        await ordinary.WaitAsync(TestContext.Current.CancellationToken);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fatal.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal("fatal", failure.Message);
    }

    [Fact(Timeout = 30_000)]
    public async Task SimultaneousFatalOperations_DoNotDeadlockAndAbortOnce()
    {
        using var barrier = new Barrier(2);
        var owner = new StrongBox<IndexWriter>();
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(SimultaneousFatalOperations_DoNotDeadlockAndAbortOnce))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 2,
                DefaultAnalyser = new SimultaneousFatalAnalyser(barrier, owner),
                MaxBufferedDocs = 100
            });
        owner.Value = writer;

        Task first = Task.Run(() => writer.AddDocumentsConcurrent([Document("first", "fatal-one")]), TestContext.Current.CancellationToken);
        Task second = Task.Run(() => writer.AddDocumentsConcurrent([Document("second", "fatal-two")]), TestContext.Current.CancellationToken);
        Task both = Task.WhenAll(first, second);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await both.WaitAsync(TestContext.Current.CancellationToken));
        Assert.True(first.IsFaulted);
        Assert.True(second.IsFaulted);
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("after", "ordinary")));
    }

    [Fact]
    public void MaintainedBuiltInAnalysers_SatisfyConcurrentOwnershipContract()
    {
        (IAnalyser Analyser, string Term)[] analysers =
        [
            (new StemmedAnalyser(), "laufen"),
            (StemmerAnalyser.Porter(), "laufen"),
            (new IcuAnalyser(), "laufen"),
            (AnalyserFactory.Create("de"), "lauf")
        ];

        for (int i = 0; i < analysers.Length; i++)
        {
            var (analyser, term) = analysers[i];
            var owner = Assert.IsAssignableFrom<IThreadLocalAnalyser>(analyser);
            IAnalyser[] owned = [owner.CreateThreadLocalAnalyser(), owner.CreateThreadLocalAnalyser()];
            Assert.NotSame(owned[0], owned[1]);
            Assert.DoesNotContain(analyser, owned);

            using var directory = new MMapDirectory(SubDir($"built_in_{i}"));
            using (var writer = new IndexWriter(directory, new IndexWriterConfig
            {
                IndexingConcurrency = 2,
                DefaultAnalyser = analyser,
                MaxBufferedDocs = 100
            }))
            {
                writer.AddDocumentsConcurrent([Document("one", "laufen"), Document("two", "laufen")]);
                writer.Commit();
            }

            using var searcher = new IndexSearcher(directory);
            Assert.Equal(2, searcher.Search(new TermQuery("body", term), 10, TestContext.Current.CancellationToken).TotalHits);
        }
    }

    [Fact]
    public void ConfiguredDefaultAndPerFieldAnalysers_AreIndependentlyOwnedAndPreserveConfiguration()
    {
        var defaultAnalyser = new RecordingConfiguredAnalyser("default-configuration");
        var fieldAnalyser = new RecordingConfiguredAnalyser("field-configuration");

        using var writer = new IndexWriter(
            new MMapDirectory(SubDir(nameof(ConfiguredDefaultAndPerFieldAnalysers_AreIndependentlyOwnedAndPreserveConfiguration))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 3,
                DefaultAnalyser = defaultAnalyser,
                FieldAnalysers = new Dictionary<string, IAnalyser> { ["special"] = fieldAnalyser }
            });

        Assert.Equal(3, defaultAnalyser.OwnedInstances.Count);
        Assert.Equal(3, fieldAnalyser.OwnedInstances.Count);
        Assert.Equal(3, defaultAnalyser.OwnedInstances.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.Equal(3, fieldAnalyser.OwnedInstances.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.All(defaultAnalyser.OwnedInstances, owned => Assert.Equal("default-configuration", owned.Configuration));
        Assert.All(fieldAnalyser.OwnedInstances, owned => Assert.Equal("field-configuration", owned.Configuration));

        // Only the writer's own analysers see the documents.
        var document = Document("1", "ordinary");
        document.Add(new TextField("special", "text"));
        writer.AddDocument(document);
        writer.AddDocumentsConcurrent([Document("2", "ordinary"), Document("3", "ordinary")]);
        Assert.Equal(0, defaultAnalyser.Calls);
        Assert.Equal(0, fieldAnalyser.Calls);
        Assert.Equal(3, defaultAnalyser.OwnedInstances.Sum(static owned => owned.Calls));
        Assert.Equal(1, fieldAnalyser.OwnedInstances.Sum(static owned => owned.Calls));
    }

    [Fact(Timeout = 30_000)]
    public async Task ConcurrentAsyncBatch_OwnsOneIndexingOperation()
    {
        var submissionReserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IndexWriter? writer = null;
        int observedOperations = 0;
        writer = new IndexWriter(new MMapDirectory(SubDir(nameof(ConcurrentAsyncBatch_OwnsOneIndexingOperation))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 2,
                MaxBufferedDocs = 1,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            FlushSubmissionReserved = () =>
            {
                observedOperations = writer!.InFlightIndexingOperationsForTests;
                submissionReserved.TrySetResult(true);
            }
        };

        using var ownedWriter = writer;
        ValueTask indexing = writer!.AddDocumentsConcurrentAsync(
            [Document("one", "alpha"), Document("two", "beta")],
            TestContext.Current.CancellationToken);
        await submissionReserved.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(1, observedOperations);
        await indexing;
    }

    [Theory(Timeout = 30_000)]
    [InlineData(1)]
    [InlineData(2)]
    public void PhysicalFlushConcurrency_DoesNotExceedConfiguredLimit(int limit)
    {
        using var exceeded = new ManualResetEventSlim();
        using var reached = new ManualResetEventSlim();
        int active = 0;
        int observedMaximum = 0;
        using var writer = new IndexWriter(new MMapDirectory(SubDir($"flush_limit_{limit}")), new IndexWriterConfig
        {
            IndexingConcurrency = 4,
            MaxBufferedDocs = 1,
            MaxConcurrentFlushes = limit,
        });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () =>
            {
                int current = Interlocked.Increment(ref active);
                UpdateMaximum(ref observedMaximum, current);
                if (current == limit)
                    reached.Set();
                if (current > limit)
                    exceeded.Set();

                // Until as many run as may, then long enough for another one to join, if anything lets it.
                reached.Wait(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
                exceeded.Wait(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
            },
            PhysicalFlushCompleted = () => Interlocked.Decrement(ref active)
        };

        writer.AddDocumentsConcurrent(Enumerable.Range(0, 12)
            .Select(i => Document(i.ToString(System.Globalization.CultureInfo.InvariantCulture), "flush"))
            .ToArray());

        // Admission is detached. Commit supplies the barrier which waits for
        // all physical work and verifies the observed limit.
        writer.Commit();

        Assert.Equal(limit, observedMaximum);
    }

    [Fact(Timeout = 30_000)]
    public void AutomaticFlush_SubmitsDetachedWorkWithoutBlockingTheProducer()
    {
        using var flushEntered = new ManualResetEventSlim();
        using var releaseFlush = new ManualResetEventSlim();
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(AutomaticFlush_SubmitsDetachedWorkWithoutBlockingTheProducer))),
            new IndexWriterConfig
            {
                MaxBufferedDocs = 1,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () =>
            {
                flushEntered.Set();
                releaseFlush.Wait(TestContext.Current.CancellationToken);
            }
        };

        writer.AddDocument(Document("one", "detached"));

        Assert.True(flushEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(Volatile.Read(ref writer.PendingFlushBytes) > 0);
        releaseFlush.Set();
        writer.Commit();
    }

    [Theory(DisplayName = "A commit cannot miss documents that another thread is handing over to a flush")]
    [InlineData(true)]
    [InlineData(false)]
    public void AutomaticFlush_IsSubmittedBeforeTheBufferIsReleased(bool atDocumentLimit)
    {
        using var writer = new IndexWriter(new MMapDirectory(SubDir($"{nameof(AutomaticFlush_IsSubmittedBeforeTheBufferIsReleased)}{atDocumentLimit}")),
            new IndexWriterConfig
            {
                IndexingConcurrency = 1,
                MaxBufferedDocs = atDocumentLimit ? 2 : 0,
                MaxQueuedBytes = atDocumentLimit ? 0 : 1,
            });
        bool? held = null;
        using var hooks = new WriterTestHooks(writer) { FlushSubmissionReserved = () => held ??= Monitor.IsEntered(writer.DwptPool![0]) };

        writer.AddDocument(Document("one", "first"));
        writer.AddDocument(Document("two", "second"));

        Assert.True(held, "Between leaving the buffer and reaching the queue, the documents were in neither.");
    }

    [Fact(Timeout = 30_000)]
    public async Task CoordinatorSubmission_ReservesOrderAtomicallyWithPendingQueueInsertion()
    {
        using var firstSubmissionEntered = new ManualResetEventSlim();
        using var releaseFirstSubmission = new ManualResetEventSlim();
        int submissions = 0;
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(CoordinatorSubmission_ReservesOrderAtomicallyWithPendingQueueInsertion))),
            new IndexWriterConfig
            {
                MaxConcurrentFlushes = 1,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            FlushSubmissionReserved = () =>
            {
                if (Interlocked.Increment(ref submissions) == 1)
                {
                    firstSubmissionEntered.Set();
                    releaseFirstSubmission.Wait(TestContext.Current.CancellationToken);
                }
            }
        };

        DwptFlushSnapshot CreateBatch(string id)
        {
            var dwpt = new DocumentsWriterPerThread(writer.DefaultAnalyser, new Dictionary<string, IAnalyser>(), writer.Config);
            dwpt.AddDocument(Document(id, "ordered"));
            lock (dwpt)
                return DwptFlushSnapshot.CaptureFrom(dwpt);
        }

        int firstOrdinal = -1;
        int secondOrdinal = -1;
        Task first = Task.Run(() => firstOrdinal = writer.FlushCoordinator.Submit(CreateBatch("first"), writer.CommitGeneration),
            TestContext.Current.CancellationToken);
        Assert.True(firstSubmissionEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        using var second = new DedicatedThreadOperation(
            () => secondOrdinal = writer.FlushCoordinator.Submit(CreateBatch("second"), writer.CommitGeneration), "second-submission");
        second.WaitUntilBlocked("A later submitter passed the reserved-order boundary.");

        releaseFirstSubmission.Set();
        await first.WaitAsync(TestContext.Current.CancellationToken);
        second.Join();
        Assert.Equal(0, firstOrdinal);
        Assert.Equal(1, secondOrdinal);
        writer.Commit();
    }

    [Fact(Timeout = 30_000)]
    public async Task SegmentOrdinalReservations_AreUniqueAcrossFlushAndMergePaths()
    {
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(SegmentOrdinalReservations_AreUniqueAcrossFlushAndMergePaths))),
            new IndexWriterConfig { MaxConcurrentFlushes = 1 });
        var reservations = new ConcurrentBag<int>();

        DwptFlushSnapshot CreateBatch(int id)
        {
            var dwpt = new DocumentsWriterPerThread(writer.DefaultAnalyser, new Dictionary<string, IAnalyser>(), writer.Config);
            dwpt.AddDocument(Document($"flush-{id}", "value"));
            lock (dwpt)
                return DwptFlushSnapshot.CaptureFrom(dwpt);
        }

        Task flushes = Task.Run(() =>
        {
            for (int i = 0; i < 32; i++)
                reservations.Add(writer.FlushCoordinator.Submit(CreateBatch(i), writer.CommitGeneration));
        }, TestContext.Current.CancellationToken);
        Task merges = Task.Run(() =>
        {
            for (int i = 0; i < 32; i++)
            {
                int start = writer.ReserveSegmentOrdinalRange(8);
                for (int ordinal = start; ordinal < start + 8; ordinal++)
                    reservations.Add(ordinal);
            }
        }, TestContext.Current.CancellationToken);

        await Task.WhenAll(flushes, merges).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(reservations.Count, reservations.Distinct().Count());
        writer.Commit();
    }

#pragma warning disable CS0618 // Covers the deprecated sequence ranges until their 5.0 removal (ADR061).
    [Fact(Timeout = 30_000)]
    public void SequenceNumberRanges_AreUniqueNonOverlappingAndPersistedOnReopen()
    {
        string path = SubDir(nameof(SequenceNumberRanges_AreUniqueNonOverlappingAndPersistedOnReopen));
        var config = new IndexWriterConfig
        {
            IndexingConcurrency = 2,
            MaxBufferedDocs = 1,
            MaxConcurrentFlushes = 2,
            MergePolicy = NoMergePolicy.Instance,
            TrackSequenceNumbers = true
        };

        using (var writer = new IndexWriter(new MMapDirectory(path), config))
        {
            writer.AddDocumentsConcurrent(Enumerable.Range(0, 20)
                .Select(i => Document(i.ToString(System.Globalization.CultureInfo.InvariantCulture), "sequence"))
                .ToArray());
            writer.Commit();
            AssertSequenceRanges(writer.CommittedSegments, expectedDocumentCount: 20);
            Assert.Equal(20, writer.NextSequenceNumber);
        }

        using var reopened = new IndexWriter(new MMapDirectory(path), config);
        AssertSequenceRanges(reopened.CommittedSegments, expectedDocumentCount: 20);
        Assert.Equal(20, reopened.NextSequenceNumber);
    }

    [Fact]
    public void EmptyCommittedIndex_RestoresSequenceNumberZero()
    {
        string path = SubDir(nameof(EmptyCommittedIndex_RestoresSequenceNumberZero));
        var config = new IndexWriterConfig { TrackSequenceNumbers = true };
        long afterOne;
        using (var writer = new IndexWriter(new MMapDirectory(SubDir("sequence-of-one")), config))
        {
            writer.AddDocument(Document("1", "one"));
            writer.Commit();
            afterOne = writer.NextSequenceNumber;
        }

        using (var writer = new IndexWriter(new MMapDirectory(path), config))
            writer.Commit();

        // It goes on as a new index does.
        using var reopened = new IndexWriter(new MMapDirectory(path), config);
        Assert.Equal(0, reopened.NextSequenceNumber);
        reopened.AddDocument(Document("1", "one"));
        reopened.Commit();
        Assert.Equal(afterOne, reopened.NextSequenceNumber);
        Assert.NotEqual(0, afterOne);
    }
#pragma warning restore CS0618

    [Fact(Timeout = 30_000)]
    public async Task FatalReconciliation_ReleasesBackpressureForAlreadyAdmittedProducer()
    {
        using var fatalEntered = new ManualResetEventSlim();
        using var releaseFatal = new ManualResetEventSlim();
        var owner = new StrongBox<IndexWriter>();
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(FatalReconciliation_ReleasesBackpressureForAlreadyAdmittedProducer))),
            new IndexWriterConfig
            {
                IndexingConcurrency = 2,
                MaxQueuedDocs = 1,
                MaxBufferedDocs = 100,
                DefaultAnalyser = new BackpressureFailureAnalyser(fatalEntered, releaseFatal, owner)
            });
        owner.Value = writer;

        Task fatal = StartBlockingProducer(() => writer.AddDocument(Document("fatal", "fatal")));
        await WaitForSignalAsync(fatalEntered, TestContext.Current.CancellationToken);

        Task blocked = StartBlockingProducer(() => writer.AddDocument(Document("blocked", "ordinary")));
        Assert.True(SpinWait.SpinUntil(
            () => writer.InFlightIndexingOperationsForTests == 2,
            TimeSpan.FromSeconds(10)), "The second producer did not enter before fatal reconciliation.");

        releaseFatal.Set();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fatal.WaitAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await blocked.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, Volatile.Read(ref writer.SemaphoreSlotsHeld));
        Assert.Equal(1, writer.BackpressureSemaphoreForTests!.CurrentCount);
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("after", "ordinary")));
    }

    [Fact]
    public void BlockIndexSortRejectionBeforeMutation_DoesNotPoisonWriter()
    {
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(BlockIndexSortRejectionBeforeMutation_DoesNotPoisonWriter))),
            new IndexWriterConfig
            {
                IndexSort = new IndexSort(Rowles.LeanCorpus.Search.Scoring.SortField.Numeric("rank"))
            });

        Assert.Throws<NotSupportedException>(() => writer.AddDocumentBlock(
        [
            Document("child", "child"),
            Document("parent", "parent")
        ]));

        var accepted = Document("after", "ordinary");
        accepted.Add(new NumericField("rank", 1));
        writer.AddDocument(accepted);
        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(SubDir(nameof(BlockIndexSortRejectionBeforeMutation_DoesNotPoisonWriter))));
        searcher.AssertFinds(new MatchAllDocsQuery(), 0);
        searcher.AssertFinds(new TermQuery("id", "after"), 0);
    }

    [Fact]
    public void OversizedBlockRejectionBeforeMutation_DoesNotPoisonWriter()
    {
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(OversizedBlockRejectionBeforeMutation_DoesNotPoisonWriter))),
            new IndexWriterConfig { MaxQueuedDocs = 1 });

        Assert.Throws<InvalidOperationException>(() => writer.AddDocumentBlock(
        [
            Document("child", "child"),
            Document("parent", "parent")
        ]));

        writer.AddDocument(Document("after", "ordinary"));
        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(SubDir(nameof(OversizedBlockRejectionBeforeMutation_DoesNotPoisonWriter))));
        searcher.AssertFinds(new MatchAllDocsQuery(), 0);
        searcher.AssertFinds(new TermQuery("id", "after"), 0);
    }

    [Fact(Timeout = 30_000)]
    public void RetainedMemoryPressure_WaitsForPhysicalFlushProgress()
    {
        using var firstFlushEntered = new ManualResetEventSlim();
        using var releaseFlush = new SemaphoreSlim(0);
        int started = 0;
        int completed = 0;
        var config = new IndexWriterConfig
        {
            MaxBufferedDocs = 1,
            MaxConcurrentFlushes = 1,
            MaxQueuedBytes = long.MaxValue,
        };
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(RetainedMemoryPressure_WaitsForPhysicalFlushProgress))), config);
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () =>
            {
                if (Interlocked.Increment(ref started) == 1)
                    firstFlushEntered.Set();
                releaseFlush.Wait(TestContext.Current.CancellationToken);
            },
            PhysicalFlushCompleted = () => Interlocked.Increment(ref completed)
        };

        writer.AddDocument(Document("one", "retained"));
        Assert.True(firstFlushEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        writer.AddDocument(Document("two", "retained"));
        writer.AddDocument(Document("three", "retained"));

        long activeBytes = Volatile.Read(ref writer.ActiveDwptBytes);
        long pendingBytes = Volatile.Read(ref writer.PendingFlushBytes);
        config.MaxQueuedBytes = activeBytes + (pendingBytes / 4);

        using var add = new DedicatedThreadOperation(() => writer.AddDocument(Document("four", "retained")), "fourth-add");
        add.WaitUntilBlocked("Producer advanced despite retained flush memory exceeding its budget.");

        for (int i = 0; i < 3; i++)
        {
            releaseFlush.Release();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref completed) == i + 1, TimeSpan.FromSeconds(10)));
            add.WaitUntilBlocked("Producer resumed before retained memory fell below its budget.");
        }

        releaseFlush.Release();
        add.Join();
        Assert.Equal(0, Volatile.Read(ref writer.PendingFlushBytes));
    }

    [Fact(Timeout = 30_000)]
    public void RetainedMemoryPressure_KeepsEveryDocument()
    {
        var config = new IndexWriterConfig
        {
            MaxBufferedDocs = 1,
            MaxConcurrentFlushes = 1,
            MaxQueuedBytes = 1
        };
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(RetainedMemoryPressure_KeepsEveryDocument))), config);

        for (int i = 0; i < 32; i++)
            writer.AddDocument(Document(i.ToString(System.Globalization.CultureInfo.InvariantCulture), "fast flush"));

        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(SubDir(nameof(RetainedMemoryPressure_KeepsEveryDocument))));
        for (int i = 0; i < 32; i++)
            Assert.Equal(1, searcher.Count(new TermQuery("id", i.ToString(System.Globalization.CultureInfo.InvariantCulture))));
    }

    [Fact(Timeout = 30_000)]
    public async Task PublishCompletedPrefix_RemovesSuccessfulStateBeforeLaterFailure()
    {
        using var firstFlushEntered = new ManualResetEventSlim();
        using var secondFlushEntered = new ManualResetEventSlim();
        using var releaseFirstFlush = new ManualResetEventSlim();
        using var releaseSecondFlush = new ManualResetEventSlim();
        int executions = 0;
        int completed = 0;
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(PublishCompletedPrefix_RemovesSuccessfulStateBeforeLaterFailure))),
            new IndexWriterConfig
            {
                MaxBufferedDocs = 1,
                MaxConcurrentFlushes = 2,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () =>
            {
                if (Interlocked.Increment(ref executions) == 1)
                {
                    firstFlushEntered.Set();
                    releaseFirstFlush.Wait(TestContext.Current.CancellationToken);
                    return;
                }
                secondFlushEntered.Set();
                releaseSecondFlush.Wait(TestContext.Current.CancellationToken);
                throw new IOException("second detached flush failed");
            },
            PhysicalFlushCompleted = () => Interlocked.Increment(ref completed)
        };

        writer.AddDocument(Document("first", "success"));
        Assert.True(firstFlushEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        writer.AddDocument(Document("second", "failure"));
        Assert.True(secondFlushEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        releaseFirstFlush.Set();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref completed) == 1, TimeSpan.FromSeconds(10)));
        releaseSecondFlush.Set();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref completed) == 2, TimeSpan.FromSeconds(10)));
        while (writer.FlushCoordinator.WaitForPhysicalProgress())
        {
        }

        lock (writer.WriteLock)
            Assert.Throws<IOException>(writer.FlushCoordinator.PublishCompletedPrefix);

        lock (writer.WriteLock)
            Assert.Throws<IOException>(writer.FlushCoordinator.DrainAndPublish);

        // Of the two documents, the one whose flush succeeded.
        var published = Assert.Single(writer.CommittedSegments);
        using var directory = new MMapDirectory(SubDir(nameof(PublishCompletedPrefix_RemovesSuccessfulStateBeforeLaterFailure)));
        using var segment = new SegmentReader(directory, published);
        Assert.Equal(1, segment.MaxDoc);
        Assert.Equal(1, segment.GetDocFreq("id", "first"));
        Assert.Equal(0, segment.GetDocFreq("id", "second"));
    }

    [Fact(Timeout = 30_000)]
    public async Task Dispose_WaitsForEveryAcceptedFlushAfterAnEarlierFailure()
    {
        using var firstFlushEntered = new ManualResetEventSlim();
        using var releaseFirstFlush = new ManualResetEventSlim();
        using var secondFlushEntered = new ManualResetEventSlim();
        using var releaseSecondFlush = new ManualResetEventSlim();
        int executions = 0;
        var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(Dispose_WaitsForEveryAcceptedFlushAfterAnEarlierFailure))),
            new IndexWriterConfig
            {
                MaxBufferedDocs = 1,
                MaxConcurrentFlushes = 2,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () =>
            {
                if (Interlocked.Increment(ref executions) == 1)
                {
                    firstFlushEntered.Set();
                    releaseFirstFlush.Wait(TestContext.Current.CancellationToken);
                    throw new IOException("first detached flush failed");
                }
                secondFlushEntered.Set();
                releaseSecondFlush.Wait(TestContext.Current.CancellationToken);
            }
        };

        writer.AddDocument(Document("first", "failure"));
        Assert.True(firstFlushEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        writer.AddDocument(Document("second", "still accepted"));
        Assert.True(secondFlushEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        releaseFirstFlush.Set();

        Task dispose = Task.Run(writer.Dispose, TestContext.Current.CancellationToken);
        Assert.False(dispose.Wait(TimeSpan.FromMilliseconds(100)), "Dispose released writer resources while accepted flush work remained active.");

        releaseSecondFlush.Set();
        var failure = await Assert.ThrowsAsync<IOException>(async () => await dispose.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal("first detached flush failed", failure.Message);
        Assert.Equal(2, Volatile.Read(ref executions));
    }

    [Fact]
    public void UnknownAnalyserOwnership_FailsAtWriterConstruction()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            new IndexWriter(new MMapDirectory(SubDir(nameof(UnknownAnalyserOwnership_FailsAtWriterConstruction))),
                new IndexWriterConfig { DefaultAnalyser = new UnsupportedAnalyser() }));

        Assert.Contains(nameof(IThreadLocalAnalyser), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DetachedFlushBatch_CleansUpOnce()
    {
        var analyser = new StandardAnalyser();
        var dwpt = new DocumentsWriterPerThread(analyser, new Dictionary<string, IAnalyser>(),
            new IndexWriterConfig { DefaultAnalyser = analyser });
        dwpt.AddDocument(Document("one", "alpha beta gamma"));

        DwptFlushSnapshot batch;
        lock (dwpt)
            batch = DwptFlushSnapshot.CaptureFrom(dwpt);

        batch.Dispose();
        batch.Dispose();

        Assert.Equal(1, batch.CleanupCountForTests);
        Assert.Equal(0, batch.Postings.AllocatedBytes);
    }

    [Fact]
    public void DetachedFlushFailure_ReturnsInjectedPostingPools()
    {
        var bytePool = new TrackingPool<byte>();
        var statePool = new TrackingPool<PostingTermState>();
        var writer = new IndexWriter(
            new MMapDirectory(SubDir(nameof(DetachedFlushFailure_ReturnsInjectedPostingPools))),
            new IndexWriterConfig
            {
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () => throw new IOException("injected posting flush failure")
        };
        var dwpt = new DocumentsWriterPerThread(
            writer.DefaultAnalyser,
            new Dictionary<string, IAnalyser>(),
            writer.Config,
            statePool,
            bytePool);

        try
        {
            dwpt.AddDocument(Document("one", "alpha beta gamma"));
            DwptFlushSnapshot snapshot;
            lock (dwpt)
                snapshot = DwptFlushSnapshot.CaptureFrom(dwpt);

            writer.FlushCoordinator.Submit(snapshot, commitGeneration: 0);
            lock (writer.WriteLock)
                Assert.Throws<IOException>(writer.FlushCoordinator.DrainAndPublish);

            dwpt.Dispose();
            Assert.Equal(0, bytePool.ActiveCount);
            Assert.Equal(0, statePool.ActiveCount);
            Assert.Equal(0, bytePool.DoubleReturnCount);
            Assert.Equal(0, statePool.DoubleReturnCount);
        }
        finally
        {
            dwpt.Dispose();
            writer.Dispose();
        }
    }

    [Fact]
    public void PhysicalFlushFailure_ReleasesPendingBytesAndPoisonsWriter()
    {
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(PhysicalFlushFailure_ReleasesPendingBytesAndPoisonsWriter))),
            new IndexWriterConfig
            {
                MaxBufferedDocs = 1,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () => throw new IOException("injected flush failure")
        };

        writer.AddDocument(Document("one", "failure"));
        Assert.Throws<IOException>(writer.Commit);
        Assert.Equal(0, Volatile.Read(ref writer.PendingFlushBytes));
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("after", "failure")));
    }

    [Theory(DisplayName = "Flush Failure: The first call after the failure reports it, and Dispose does not again")]
    [InlineData("commit")]
    [InlineData("commit async")]
    [InlineData("commit inside")]
    [InlineData("prepare")]
    [InlineData("prepare inside")]
    [InlineData("refresh")]
    [InlineData("snapshot")]
    public async Task FlushFailure_IsReportedOnce(string call)
    {
        var writer = new IndexWriter(new MMapDirectory(SubDir($"{nameof(FlushFailure_IsReportedOnce)}_{call}")),
            new IndexWriterConfig { MaxBufferedDocs = 1 });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () => throw new IOException("injected flush failure")
        };

        writer.AddDocument(Document("one", "failure"));
        Assert.True(SpinWait.SpinUntil(() => writer.HasIndexingFailed, TimeSpan.FromSeconds(30)));

        var failure = await Assert.ThrowsAsync<IOException>(async () =>
        {
            switch (call)
            {
                case "commit": writer.Commit(); break;
                case "commit async": await writer.CommitAsync(TestContext.Current.CancellationToken); break;
                // As when the flush fails just after the call has begun.
                case "commit inside": CommitManager.CommitWithLocks(writer); break;
                case "prepare": writer.PrepareCommit(); break;
                case "prepare inside": CommitManager.PrepareCommit(writer); break;
                case "refresh": writer.GetNrtSegments(); break;
                default: writer.CreateSnapshot(); break;
            }
        });
        Assert.Equal("injected flush failure", failure.Message);
        Assert.Equal(0, Volatile.Read(ref writer.PendingFlushBytes));
        writer.Dispose();
    }

    [Fact]
    public void CommitPhysicalFlushFailure_PoisonsWriter()
    {
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(CommitPhysicalFlushFailure_PoisonsWriter))),
            new IndexWriterConfig
            {
                MaxBufferedDocs = 100,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () => throw new IOException("injected commit flush failure")
        };

        writer.AddDocument(Document("one", "buffered"));
        Assert.Throws<IOException>(writer.Commit);
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("after", "failure")));
    }

    [Fact]
    public void DocumentBlock_BackpressureRaceWithFlushFailure_ReleasesAllPermits()
    {
        using var flushStarted = new ManualResetEventSlim();
        using var releaseFlush = new ManualResetEventSlim();
        var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(DocumentBlock_BackpressureRaceWithFlushFailure_ReleasesAllPermits))),
            new IndexWriterConfig
            {
                MaxQueuedDocs = 2,
                MaxBufferedDocs = 100,
            });
        using var hooks = new WriterTestHooks(writer)
        {
            PhysicalFlushStarted = () =>
            {
                flushStarted.Set();
                releaseFlush.Wait(TestContext.Current.CancellationToken);
                throw new IOException("injected flush failure");
            }
        };
        var semaphore = writer.BackpressureSemaphoreForTests;
        Assert.NotNull(semaphore);

        try
        {
            writer.AddDocument(Document("buffered", "first slot"));
            Assert.Equal(1, semaphore!.CurrentCount);

            Task block = Task.Run(() => writer.AddDocumentBlock([
                Document("child", "second slot"),
                Document("parent", "flush failure races with admission")
            ]), TestContext.Current.CancellationToken);

            Assert.True(flushStarted.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            // The physical worker can start before the producer reacquires the
            // permit released when its buffered document was detached.
            Assert.True(SpinWait.SpinUntil(
                () => semaphore.CurrentCount == 0,
                TimeSpan.FromSeconds(10)));
            releaseFlush.Set();

            Exception? blockFailure = Record.Exception(() => block.GetAwaiter().GetResult());
            if (blockFailure is not null)
            {
                var rejection = Assert.IsType<InvalidOperationException>(blockFailure);
                Assert.IsType<IOException>(rejection.InnerException);
            }

            Assert.Throws<IOException>(writer.Commit);
            Assert.Equal(2, semaphore.CurrentCount);
            Assert.Equal(0, Volatile.Read(ref writer.SemaphoreSlotsHeld));
        }
        finally
        {
            releaseFlush.Set();
            try
            {
                writer.Dispose();
            }
            catch (IOException)
            {
                // Commit has already observed the injected physical flush failure.
            }
        }
    }

    [Fact]
    public void ConcurrentVectorDimensionRejection_RemainsRecoverable()
    {
        using var writer = new IndexWriter(new MMapDirectory(SubDir(nameof(ConcurrentVectorDimensionRejection_RemainsRecoverable))),
            new IndexWriterConfig { IndexingConcurrency = 2, MaxBufferedDocs = 100 });
        var accepted = Document("accepted", "vector");
        accepted.Add(new VectorField("embedding", new float[] { 1, 2, 3 }));
        writer.AddDocumentsConcurrent([accepted]);

        var rejected = Document("rejected", "vector");
        rejected.Add(new VectorField("embedding", new float[] { 1, 2 }));
        Assert.Throws<ArgumentException>(() => writer.AddDocumentsConcurrent([rejected]));

        writer.AddDocument(Document("after", "usable"));
        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(SubDir(nameof(ConcurrentVectorDimensionRejection_RemainsRecoverable))));
        Assert.Equal(2, searcher.Count(new MatchAllDocsQuery()));
        Assert.Equal(1, searcher.Count(new TermQuery("id", "accepted")));
        Assert.Equal(1, searcher.Count(new TermQuery("id", "after")));
    }

    private string SubDir(string name)
    {
        string path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static Task StartBlockingProducer(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true
        };
        thread.Start();
        return completion.Task;
    }

    private static async Task WaitForSignalAsync(ManualResetEventSlim signal, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!signal.IsSet && DateTime.UtcNow < deadline)
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);

        Assert.True(signal.IsSet, "The expected producer did not reach its synchronisation point.");
    }

    private static LeanDocument Document(string id, string body)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new TextField("body", body));
        return document;
    }

#pragma warning disable CS0618 // Covers the deprecated sequence ranges until their 5.0 removal (ADR061).
    private static void AssertSequenceRanges(IEnumerable<SegmentInfo> segments, int expectedDocumentCount)
    {
        var ranges = segments
            .Select(segment => (segment.MinSequenceNumber, segment.MaxSequenceNumber))
            .OrderBy(range => range.MinSequenceNumber)
            .ToArray();

        Assert.NotEmpty(ranges);
        Assert.All(ranges, range =>
        {
            Assert.NotNull(range.MinSequenceNumber);
            Assert.NotNull(range.MaxSequenceNumber);
        });

        long expectedStart = 0;
        foreach (var (start, end) in ranges)
        {
            Assert.Equal(expectedStart, start!.Value);
            Assert.True(end!.Value >= start.Value);
            expectedStart = end.Value + 1;
        }
        Assert.Equal(expectedDocumentCount, expectedStart);
    }
#pragma warning restore CS0618

    private static void UpdateMaximum(ref int target, int candidate)
    {
        int current = Volatile.Read(ref target);
        while (candidate > current)
        {
            int observed = Interlocked.CompareExchange(ref target, candidate, current);
            if (observed == current)
                return;
            current = observed;
        }
    }

    /// <summary>
    /// Makes the buffer this thread is adding to refuse a word. The words before it cannot be taken back, so the writer
    /// has to stop. A failure of the analyser alone costs only its own document.
    /// </summary>
    private static void FailFatally(IndexWriter writer, ISpanTokenSink sink, string message)
    {
        writer.DwptPool!.Single(Monitor.IsEntered).Postings.Freeze();
        try
        {
            sink.Add("word", 0, 4);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException(message, exception);
        }
    }

    private sealed class ThrowingAnalyser(ManualResetEventSlim lowEntered, StrongBox<IndexWriter> owner) : IThreadLocalAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            if (input.SequenceEqual("fatal-low"))
                lowEntered.Set();
            else if (input.SequenceEqual("fatal-high") && !lowEntered.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The lower document did not start.");
            if (input.StartsWith("fatal"))
                FailFatally(owner.Value!, sink, input.ToString());
            sink.Add(input, 0, input.Length);
        }

        public IAnalyser CreateThreadLocalAnalyser() => new ThrowingAnalyser(lowEntered, owner);
    }

    private sealed class BlockingFailureAnalyser : IThreadLocalAnalyser
    {
        private readonly ManualResetEventSlim _ordinaryEntered;
        private readonly ManualResetEventSlim _releaseOrdinary;
        private readonly ManualResetEventSlim _fatalEntered;
        private readonly StrongBox<IndexWriter> _owner;

        public BlockingFailureAnalyser(
            ManualResetEventSlim ordinaryEntered,
            ManualResetEventSlim releaseOrdinary,
            ManualResetEventSlim fatalEntered,
            StrongBox<IndexWriter> owner)
        {
            _owner = owner;
            _ordinaryEntered = ordinaryEntered;
            _releaseOrdinary = releaseOrdinary;
            _fatalEntered = fatalEntered;
        }

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            if (input.SequenceEqual("ordinary".AsSpan()))
            {
                _ordinaryEntered.Set();
                if (!_releaseOrdinary.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The test did not release the admitted producer.");
            }
            else if (input.SequenceEqual("fatal".AsSpan()))
            {
                _fatalEntered.Set();
                FailFatally(_owner.Value!, sink, "fatal");
            }

            sink.Add(input, 0, input.Length);
        }

        public IAnalyser CreateThreadLocalAnalyser() => new BlockingFailureAnalyser(
            _ordinaryEntered,
            _releaseOrdinary,
            _fatalEntered,
            _owner);
    }

    private sealed class BackpressureFailureAnalyser : IThreadLocalAnalyser
    {
        private readonly ManualResetEventSlim _fatalEntered;
        private readonly ManualResetEventSlim _releaseFatal;
        private readonly StrongBox<IndexWriter> _owner;

        public BackpressureFailureAnalyser(ManualResetEventSlim fatalEntered, ManualResetEventSlim releaseFatal, StrongBox<IndexWriter> owner)
        {
            _owner = owner;
            _fatalEntered = fatalEntered;
            _releaseFatal = releaseFatal;
        }

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            if (input.SequenceEqual("fatal".AsSpan()))
            {
                _fatalEntered.Set();
                if (!_releaseFatal.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The test did not release the fatal producer.");
                FailFatally(_owner.Value!, sink, "fatal");
            }

            sink.Add(input, 0, input.Length);
        }

        public IAnalyser CreateThreadLocalAnalyser() => new BackpressureFailureAnalyser(_fatalEntered, _releaseFatal, _owner);
    }

    private sealed class SimultaneousFatalAnalyser : IThreadLocalAnalyser
    {
        private readonly Barrier _barrier;
        private readonly StrongBox<IndexWriter> _owner;

        public SimultaneousFatalAnalyser(Barrier barrier, StrongBox<IndexWriter> owner) => (_barrier, _owner) = (barrier, owner);

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            if (input.StartsWith("fatal"))
            {
                if (!_barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The simultaneous fatal operations did not both reach analysis.");
                FailFatally(_owner.Value!, sink, input.ToString());
            }

            sink.Add(input, 0, input.Length);
        }

        public IAnalyser CreateThreadLocalAnalyser() => new SimultaneousFatalAnalyser(_barrier, _owner);
    }

    private sealed class UnsupportedAnalyser : IAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink) => sink.Add(input, 0, input.Length);
    }

    private sealed class TrackingPool<T> : ArrayPool<T>
    {
        private readonly HashSet<T[]> _active = [];

        internal int ActiveCount => _active.Count;
        internal int DoubleReturnCount { get; private set; }

        public override T[] Rent(int minimumLength)
        {
            var array = new T[Math.Max(minimumLength, 256)];
            _active.Add(array);
            return array;
        }

        public override void Return(T[] array, bool clearArray = false)
        {
            if (!_active.Remove(array))
                DoubleReturnCount++;
            if (clearArray)
                Array.Clear(array);
        }
    }

    private sealed class RecordingConfiguredAnalyser : IThreadLocalAnalyser
    {
        private readonly List<RecordingConfiguredAnalyser> _ownedInstances;

        public RecordingConfiguredAnalyser(string configuration)
            : this(configuration, [])
        {
        }

        private RecordingConfiguredAnalyser(string configuration, List<RecordingConfiguredAnalyser> ownedInstances)
        {
            Configuration = configuration;
            _ownedInstances = ownedInstances;
        }

        public string Configuration { get; }

        public IReadOnlyList<RecordingConfiguredAnalyser> OwnedInstances => _ownedInstances;

        internal int Calls;

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            Interlocked.Increment(ref Calls);
            sink.Add(input, 0, input.Length);
        }

        public IAnalyser CreateThreadLocalAnalyser()
        {
            var owned = new RecordingConfiguredAnalyser(Configuration, _ownedInstances);
            _ownedInstances.Add(owned);
            return owned;
        }
    }
}
