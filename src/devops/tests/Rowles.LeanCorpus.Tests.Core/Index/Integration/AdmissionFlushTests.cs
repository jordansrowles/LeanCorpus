using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Admission backpressure (<see cref="IndexWriterConfig.MaxQueuedDocs"/>) detaches only the largest
/// per-thread buffer when it is exhausted, rather than flushing every buffer into its own segment.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class AdmissionFlushTests : IClassFixture<TestDirectoryFixture>
{
    private const int Producers = 4;
    private readonly TestDirectoryFixture _fixture;

    public AdmissionFlushTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Admission: Exhaustion Flushes Only The Largest Per-Thread Buffer")]
    public void Exhaustion_FlushesOnlyLargestBuffer()
    {
        string path = Path.Combine(_fixture.Path, $"admission-{Guid.NewGuid():N}");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            IndexingConcurrency = Producers,
            MaxQueuedDocs = 40,
            MaxBufferedDocs = 0,
            MergePolicy = NoMergePolicy.Instance,
        });

        // Thread IDs can collide modulo the pool length. Hold the other slots on a
        // separate thread so normal admission has exactly one available buffer.
        var pool = writer.DwptPool!;
        int next = 0;
        int[] counts = [13, 9, 9, 9];
        for (int slot = 0; slot < counts.Length; slot++)
        {
            var others = pool.Where((_, index) => index != slot).ToArray();
            using var ready = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                foreach (var buffer in others)
                    Monitor.Enter(buffer);
                try
                {
                    ready.Set();
                    release.Wait();
                }
                finally
                {
                    foreach (var buffer in others)
                        Monitor.Exit(buffer);
                }
            });
            holder.Start();
            try
            {
                Assert.True(ready.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                for (int i = 0; i < counts[slot]; i++)
                    writer.AddDocument(Doc(next++));
            }
            finally
            {
                release.Set();
                holder.Join();
            }
        }

        int[] before = pool.Select(static dwpt => dwpt.DocCount).ToArray();
        Assert.Equal(counts, before);
        Assert.Equal(40, before.Sum());

        // The semaphore is exhausted: this admission must detach one buffer, the largest.
        writer.AddDocument(Doc(next++));
        lock (writer.WriteLock)
            DwptManager.WaitForPendingFlushes(writer);

        Assert.Single(writer.CommittedSegments);
        Assert.Equal(before.Max(), writer.CommittedSegments[0].DocCount);
        Assert.Equal(41 - before.Max(), writer.DwptPool!.Sum(static dwpt => dwpt.DocCount));

        writer.Commit();
        Assert.Equal(41, writer.CommittedSegments.Sum(static segment => segment.DocCount));
    }

    [Fact(DisplayName = "Admission: Concurrent Producers At Capacity One Complete Without Stalling", Timeout = 30_000)]
    public async Task ConcurrentProducersAtCapacityOne_Complete()
    {
        string path = Path.Combine(_fixture.Path, $"admission-one-{Guid.NewGuid():N}");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            IndexingConcurrency = Producers,
            MaxQueuedDocs = 1,
            MaxBufferedDocs = 0,
            MergePolicy = NoMergePolicy.Instance,
        });

        var producers = Enumerable.Range(0, Producers).Select(producer => Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
                writer.AddDocument(Doc(producer * 50 + i));
        }, TestContext.Current.CancellationToken)).ToArray();
        await Task.WhenAll(producers);

        await writer.CommitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(Producers * 50, writer.CommittedSegments.Sum(static segment => segment.LiveDocCount));
        using var searcher = new IndexSearcher(directory);
        for (int id = 0; id < Producers * 50; id++)
            Assert.Equal(1, searcher.Count(new TermQuery("id", id.ToString(CultureInfo.InvariantCulture))));
    }

    private static LeanDocument Doc(int id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture), stored: true));
        document.Add(new TextField("body", $"admission document {id}", stored: false));
        return document;
    }
}
