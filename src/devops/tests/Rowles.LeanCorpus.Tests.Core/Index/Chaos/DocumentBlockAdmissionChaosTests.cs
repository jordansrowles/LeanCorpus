using System.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Issue #166: document blocks acquire <see cref="IndexWriterConfig.MaxQueuedDocs"/> permits one at a
/// time, and permits return only when a writer is detached for flushing. Concurrent blocks that each
/// hold part of their permits while every writer is empty can wait for one another indefinitely.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class DocumentBlockAdmissionChaosTests : IClassFixture<ChaosDirectoryFixture>
{
    private static readonly TimeSpan RoundTimeout = TimeSpan.FromSeconds(15);

    private readonly ChaosDirectoryFixture _fixture;

    public DocumentBlockAdmissionChaosTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    #region Tests

    [Fact(DisplayName = "Admission: Concurrent Document Blocks Always Make Progress")]
    public void ConcurrentDocumentBlocks_AlwaysMakeProgress()
    {
        int rounds = Math.Max(1, ChaosConfig.FsCheckIterations);
        int producers = Math.Max(4, Environment.ProcessorCount * 2);
        for (int round = 0; round < rounds; round++)
        {
            var random = new Random(round); // NOSONAR S2245: deterministic test data
            int maxQueuedDocs = random.Next(4, 9);
            RunRound(round, producers, maxQueuedDocs, blockSize: maxQueuedDocs, blocksPerProducer: 3);
        }
    }

    #endregion

    #region Helpers

    private void RunRound(int round, int producers, int maxQueuedDocs, int blockSize, int blocksPerProducer)
    {
        string path = Path.Combine(_fixture.Path, $"block-admission-{round}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig
        {
            IndexingConcurrency = producers,
            MaxQueuedDocs = maxQueuedDocs,
            MaxBufferedDocs = 100_000,
        });
        var semaphore = writer.BackpressureSemaphoreForTests;
        Assert.NotNull(semaphore);

        using var start = new Barrier(producers);
        var completions = new Task[producers];
        for (int p = 0; p < producers; p++)
        {
            int producer = p;
            completions[p] = StartBlockingProducer(() =>
            {
                start.SignalAndWait();
                for (int b = 0; b < blocksPerProducer; b++)
                    writer.AddDocumentBlock(Block(producer, b, blockSize));
            });
        }

        var stopwatch = Stopwatch.StartNew();
        bool completed = Task.WaitAll(completions, RoundTimeout);
        if (!completed)
        {
            string state = DescribeAdmissionState(writer, semaphore!, completions);
            // Dispose cancels the shutdown token first, so producers stuck in admission unwind with
            // ObjectDisposedException rather than hanging the suite.
            try { writer.Dispose(); } catch (Exception) { /* teardown after a reproduced hang */ }
            Assert.Fail(
                $"Admission deadlock reproduced in round {round} after {stopwatch.Elapsed.TotalSeconds:F1}s " +
                $"(producers={producers}, MaxQueuedDocs={maxQueuedDocs}, blockSize={blockSize}). {state}");
        }

        try
        {
            Task.WaitAll(completions);
            writer.Commit();
            Assert.Equal(maxQueuedDocs, semaphore!.CurrentCount);
            Assert.Equal(0, Volatile.Read(ref writer.SemaphoreSlotsHeld));

            // Every document of every block is there once.
            using var searcher = new IndexSearcher(new MMapDirectory(path));
            Assert.Equal(producers * blocksPerProducer * blockSize, searcher.Count(new MatchAllDocsQuery()));
            for (int producer = 0; producer < producers; producer++)
            {
                for (int block = 0; block < blocksPerProducer; block++)
                {
                    for (int i = 0; i < blockSize; i++)
                        Assert.Equal(1, searcher.Count(new TermQuery("id", $"p{producer}-b{block}-d{i}")));
                }
            }
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static string DescribeAdmissionState(IndexWriter writer, SemaphoreSlim semaphore, Task[] completions)
    {
        int bufferedDocs = writer.DwptPool?.Sum(dwpt => Volatile.Read(ref dwpt.DocCount)) ?? -1;
        int finished = completions.Count(task => task.IsCompleted);
        return $"Free permits={semaphore.CurrentCount}, held slots={Volatile.Read(ref writer.SemaphoreSlotsHeld)}, " +
            $"buffered documents={bufferedDocs}, pending flush bytes={Volatile.Read(ref writer.PendingFlushBytes)}, " +
            $"producers finished={finished}/{completions.Length}.";
    }

    private static List<LeanDocument> Block(int producer, int block, int size)
    {
        var documents = new List<LeanDocument>(size);
        for (int i = 0; i < size; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"p{producer}-b{block}-d{i}"));
            document.Add(new TextField("body", i == size - 1 ? "parent" : "child"));
            documents.Add(document);
        }

        return documents;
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

    #endregion
}
