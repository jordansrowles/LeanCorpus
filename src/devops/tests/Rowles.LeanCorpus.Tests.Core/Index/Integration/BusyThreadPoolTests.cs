using System.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BusyThreadPoolCollection
{
    public const string Name = "Busy thread pool";
}

/// <summary>
/// An application may keep every thread-pool thread busy or waiting, for example with many requests that index at once.
/// The writer must still finish its own work. The tests fill the pool, so nothing else runs beside them.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Collection(BusyThreadPoolCollection.Name)]
public sealed class BusyThreadPoolTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    /// <summary>The pool adds about one or two threads a second, so work queued behind these waits far longer than the limit.</summary>
    private const int Blocked = 200;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Theory(DisplayName = "Busy thread pool: Adding, committing and closing do not wait for a free pool thread")]
    [InlineData(1, 256, 400)]
    [InlineData(4, 256, 400)]
    [InlineData(1, 0.05, 30)] // Adding a document waits for the flush before it.
    public void Writer_FinishesItsOwnWork(int concurrentFlushes, double ramBufferSizeMB, int count)
    {
        string path = Path.Combine(fixture.Path, $"busy-{concurrentFlushes}-{count}");
        using var release = new ManualResetEventSlim();
        using var filled = new CountdownEvent(Environment.ProcessorCount);
        int waiting = 0;
        for (int i = 0; i < Blocked; i++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                if (Interlocked.Increment(ref waiting) <= Environment.ProcessorCount)
                    filled.Signal();
                release.Wait();
            }, null);
        }

        Exception? failure = null;
        var clock = Stopwatch.StartNew();
        // Not a pool thread, which would run its own queued work.
        var thread = new Thread(() =>
        {
            try
            {
                filled.Wait();
                using var directory = new MMapDirectory(path);
                using var writer = new IndexWriter(directory, new IndexWriterConfig
                {
                    DurableCommits = false,
                    MaxBufferedDocs = 50,
                    MaxConcurrentFlushes = concurrentFlushes,
                    RamBufferSizeMB = ramBufferSizeMB,
                });
                for (int i = 0; i < count; i++)
                    writer.AddDocument(Document(i));
                writer.Commit();
                for (int i = 0; i < count / 3; i++)
                    writer.AddDocument(Document(count + i));
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.Start();
        bool finished;
        try
        {
            finished = thread.Join(Limit);
        }
        finally
        {
            release.Set();
        }
        thread.Join();

        Assert.Null(failure);
        Assert.True(finished, $"The writer waited for a free pool thread: {clock.Elapsed.TotalSeconds:0.0} seconds.");
        using var index = new MMapDirectory(path);
        using var searcher = new IndexSearcher(index);
        Assert.Equal(count, searcher.Search(new TermQuery("body", "greene"), count).TotalHits);
    }

    private static LeanDocument Document(int id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        document.Add(new TextField("body", $"graham greene {id}"));
        return document;
    }
}
