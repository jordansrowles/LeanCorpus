using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Deterministic regression coverage for #166: concurrent document blocks must not split the
/// admission permits between them.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class BlockAdmissionGateTests : IClassFixture<TestDirectoryFixture>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly TestDirectoryFixture _fixture;

    public BlockAdmissionGateTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Block Admission: A Waiting Block Holds No Permits While Another Block Is Partial")]
    public void WaitingBlock_HoldsNoPermitsWhileAnotherBlockIsPartial()
    {
        const int maxQueuedDocs = 4;
        const int blockSize = 3;
        using var firstPartial = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var secondAcquired = new ManualResetEventSlim();
        Thread? first = null;
        DedicatedThreadOperation? second = null;
        int secondThreadId = 0;
        int firstPermits = 0;

        var config = new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            MaxQueuedDocs = maxQueuedDocs,
            IndexingConcurrency = 2,
            MaxBufferedDocs = 100_000,
        };

        string path = Path.Combine(_fixture.Path, $"block-gate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        using var hooks = new WriterTestHooks(writer)
        {
            AdmissionPermitAcquired = () =>
            {
                if (Thread.CurrentThread == first && Interlocked.Increment(ref firstPermits) == 2)
                {
                    // Pause the first block holding two of its three permits.
                    firstPartial.Set();
                    releaseFirst.Wait(Timeout);
                }
                else if (Environment.CurrentManagedThreadId == Volatile.Read(ref secondThreadId))
                {
                    secondAcquired.Set();
                }
            }
        };
        var semaphore = writer.BackpressureSemaphoreForTests!;

        Exception? firstError = null;
        first = new Thread(() => firstError = Capture(() => writer.AddDocumentBlock(Block("a", blockSize))));
        first.Start();
        Assert.True(firstPartial.Wait(Timeout), "The first block did not reach its partial permit set.");

        second = new DedicatedThreadOperation(() =>
        {
            Volatile.Write(ref secondThreadId, Environment.CurrentManagedThreadId);
            writer.AddDocumentBlock(Block("b", blockSize));
        }, "second-block");
        // Without the gate the second block takes the two free permits, and neither block can finish.
        second.WaitUntilBlocked();
        Assert.False(secondAcquired.IsSet, "The second block acquired a permit while the first held a partial set.");
        Assert.Equal(maxQueuedDocs - 2, semaphore.CurrentCount);

        releaseFirst.Set();
        Assert.True(first.Join(Timeout), "The first block did not complete.");
        second.Dispose();
        Assert.Null(firstError);

        writer.Commit();
        Assert.Equal(maxQueuedDocs, semaphore.CurrentCount);
        Assert.Equal(0, Volatile.Read(ref writer.SemaphoreSlotsHeld));
    }

    [Fact(DisplayName = "Block Admission: A Rejected Block Returns Every Permit And The Gate")]
    public void RejectedBlock_ReturnsEveryPermitAndGate()
    {
        const int maxQueuedDocs = 4;
        string path = Path.Combine(_fixture.Path, $"block-gate-reject-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        int calls = 0;
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            MaxQueuedDocs = maxQueuedDocs,
        });
        using var hooks = new WriterTestHooks(writer)
        {
            AdmissionPermitAcquired = () =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                    throw new InvalidOperationException("injected admission failure");
            }
        };

        Assert.Throws<InvalidOperationException>(() => writer.AddDocumentBlock(Block("a", 3)));
        Assert.Equal(maxQueuedDocs, writer.BackpressureSemaphoreForTests!.CurrentCount);
        Assert.Equal(0, Volatile.Read(ref writer.SemaphoreSlotsHeld));
        Assert.Equal(1, writer.BlockAdmissionGate!.CurrentCount);

        writer.AddDocumentBlock(Block("b", 3));
        writer.Commit();
        Assert.Equal(maxQueuedDocs, writer.BackpressureSemaphoreForTests!.CurrentCount);
    }

    [Fact(DisplayName = "Block Admission: Shutdown Releases A Block Waiting On The Gate")]
    public void Shutdown_ReleasesBlockWaitingOnGate()
    {
        const int maxQueuedDocs = 4;
        using var firstPartial = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        Thread? first = null;
        int firstPermits = 0;

        string path = Path.Combine(_fixture.Path, $"block-gate-shutdown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            MaxQueuedDocs = maxQueuedDocs,
            IndexingConcurrency = 2,
            MaxBufferedDocs = 100_000,
        });
        using var hooks = new WriterTestHooks(writer)
        {
            AdmissionPermitAcquired = () =>
            {
                if (Thread.CurrentThread == first && Interlocked.Increment(ref firstPermits) == 2)
                {
                    firstPartial.Set();
                    releaseFirst.Wait(Timeout);
                }
            }
        };

        Exception? firstError = null;
        Exception? secondError = null;
        first = new Thread(() => firstError = Capture(() => writer.AddDocumentBlock(Block("a", 3))));
        var second = new Thread(() => secondError = Capture(() => writer.AddDocumentBlock(Block("b", 3))));
        first.Start();
        Assert.True(firstPartial.Wait(Timeout), "The first block did not reach its partial permit set.");
        second.Start();
        Assert.False(second.Join(TimeSpan.FromMilliseconds(250)), "The second block did not wait on the gate.");

        // It waits at the gate: the first block holds that, and the two free permits are untouched.
        Assert.Equal((0, 2), (writer.BlockAdmissionGate!.CurrentCount, writer.BackpressureSemaphoreForTests!.CurrentCount));

        // Disposal cancels the gate wait before it drains the paused first block.
        var disposer = new Thread(writer.Dispose);
        disposer.Start();
        Assert.True(second.Join(Timeout), "Shutdown did not release the block waiting on the gate.");
        Assert.IsType<ObjectDisposedException>(secondError);

        releaseFirst.Set();
        Assert.True(first.Join(Timeout), "The paused block did not finish after release.");
        Assert.True(disposer.Join(Timeout), "Disposal did not finish.");
        Assert.True(firstError is null or ObjectDisposedException, $"Unexpected first block failure: {firstError}");
    }

    private static Exception? Capture(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static List<LeanDocument> Block(string prefix, int size)
    {
        var block = new List<LeanDocument>(size);
        for (int i = 0; i < size; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"{prefix}{i}"));
            document.Add(new TextField("body", i == size - 1 ? "parent" : "child"));
            block.Add(document);
        }
        return block;
    }
}
