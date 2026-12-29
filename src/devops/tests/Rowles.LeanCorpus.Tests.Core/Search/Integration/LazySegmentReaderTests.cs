using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class LazySegmentReaderTests : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "ll_lazy_");

    [Fact(DisplayName = "Index Searcher: 1500 Segments Open Without Loading Heavy Reader States")]
    public void Constructor_ManyMinimalSegments_LoadsNoHeavyReaderStates()
    {
        Directory.CreateDirectory(_path);
        using var directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            MaxBufferedDocs = 1,
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = false,
        }))
        {
            for (int i = 0; i < 1_500; i++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", "shared", stored: false));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig
        {
            EnableQueryCache = false,
            MaxCachedSegmentReaders = 32,
        });

        Assert.Equal(1_500, searcher.GetSegmentReaders().Count);
        Assert.Equal(0, searcher.CachedSegmentReaderCount);
        Assert.Equal(0, searcher.LoadedSegmentReaderCount);
    }

    [Fact(DisplayName = "Index Searcher: Rejects Segment Reader Cache Capacity Below One")]
    public void Constructor_InvalidReaderCountOrByteCapacity_Throws()
    {
        Directory.CreateDirectory(_path);
        using var directory = new MMapDirectory(_path);
        var config = new IndexSearcherConfig { MaxCachedSegmentReaders = 0 };
        Assert.Throws<ArgumentOutOfRangeException>(() => new IndexSearcher(directory, config));
        config = new IndexSearcherConfig { MaxCachedSegmentReaderBytes = 0 };
        Assert.Throws<ArgumentOutOfRangeException>(() => new IndexSearcher(directory, config));
    }

    [Fact(DisplayName = "Index Searcher: Oversized DocValues State Is Evicted After Its Last Lease")]
    public void ResourceBudget_OversizedDocValuesStateIsEvictedAfterLastLease()
    {
        Directory.CreateDirectory(_path);
        using var directory = new MMapDirectory(_path);
        byte[] payload = new byte[512 * 1024];
        new Random(41).NextBytes(payload);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            MaxBufferedDocs = 1,
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = false,
        }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "resource", stored: false));
            document.Add(new BinaryField("payload", payload));
            writer.AddDocument(document);
            writer.Commit();
        }

        Rowles.LeanCorpus.Diagnostics.SegmentReaderCacheMetricsSnapshot countOnlyMetrics;
        using (var countOnlySearcher = new IndexSearcher(directory, new IndexSearcherConfig
        {
            MaxCachedSegmentReaders = 8,
            MaxCachedSegmentReaderBytes = long.MaxValue,
            ParallelSearch = false,
        }))
        {
            var countOnlyReader = Assert.Single(countOnlySearcher.GetSegmentReaders());
            _ = countOnlyReader.GetBinaryDocValues("payload");
            countOnlyMetrics = countOnlySearcher.SegmentReaderCacheMetrics;
        }

        Assert.Equal(1, countOnlyMetrics.EntryCount);
        Assert.True(countOnlyMetrics.DocValuesBytes >= payload.Length);
        Assert.True(countOnlyMetrics.RetainedBytes > 64 * 1024);

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig
        {
            MaxCachedSegmentReaders = 8,
            MaxCachedSegmentReaderBytes = 64 * 1024,
            ParallelSearch = false,
        });
        var reader = Assert.Single(searcher.GetSegmentReaders());
        using var activeLease = reader.AcquireReadLease();

        byte[][][] values = Assert.IsType<byte[][][]>(reader.GetBinaryDocValues("payload"));
        Assert.Equal(payload, Assert.Single(Assert.Single(values)));

        var activeMetrics = searcher.SegmentReaderCacheMetrics;
        Assert.Equal(1, activeMetrics.EntryCount);
        Assert.True(activeMetrics.DocValuesBytes >= payload.Length);
        Assert.True(activeMetrics.RetainedBytes > activeMetrics.MaximumRetainedBytes);

        activeLease.Dispose();

        var releasedMetrics = searcher.SegmentReaderCacheMetrics;
        Assert.Equal(0, releasedMetrics.EntryCount);
        Assert.Equal(0, releasedMetrics.RetainedBytes);
        Assert.True(releasedMetrics.EvictionCount > 0);
    }

    [Fact(DisplayName = "Index Searcher: Resident State Dispose Waits For Active Reader Lease")]
    public async Task Dispose_CachedState_WaitsForActiveReaderLease()
    {
        Directory.CreateDirectory(_path);
        using var directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            MaxBufferedDocs = 8,
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = false,
        }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "resident", stored: false));
            writer.AddDocument(document);
            writer.Commit();
        }

        var searcher = new IndexSearcher(directory, new IndexSearcherConfig
        {
            EnableQueryCache = false,
            MaxCachedSegmentReaders = 8,
        });
        Assert.Equal(1, searcher.Search(new TermQuery("body", "resident"), 10, TestContext.Current.CancellationToken).TotalHits);
        var lease = searcher.GetSegmentReaders()[0].AcquireReadLease();

        var dispose = Task.Run(searcher.Dispose, TestContext.Current.CancellationToken);
        try
        {
            await WaitUntilRejectedAsync(
                () => searcher.GetSegmentReaders()[0].AcquireReadLease());
            Assert.False(dispose.IsCompleted);
        }
        finally
        {
            lease.Dispose();
        }
        await dispose.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
    }

    [Fact(DisplayName = "MMap Directory: Dispose Waits For Active Segment Reader Lease")]
    public async Task DirectoryDispose_ActiveSegmentReaderLease_WaitsForLease()
    {
        Directory.CreateDirectory(_path);
        var directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            MaxBufferedDocs = 8,
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = false,
        }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "resident", stored: false));
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig
        {
            EnableQueryCache = false,
            MaxCachedSegmentReaders = 8,
        });
        var lease = searcher.GetSegmentReaders()[0].AcquireReadLease();

        var dispose = Task.Run(directory.Dispose, TestContext.Current.CancellationToken);
        try
        {
            await WaitUntilRejectedAsync(() => directory.AcquireOperationLease());
            Assert.False(dispose.IsCompleted);
        }
        finally
        {
            lease.Dispose();
        }
        await dispose.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
    }

    [Fact(DisplayName = "Index Searcher: Retained Positions Cursor Survives Searcher Disposal")]
    public void Dispose_RetainedPositionsCursor_DefersStateReclamation()
    {
        Directory.CreateDirectory(_path);
        using var directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            MaxBufferedDocs = 8,
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = false,
        }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "resident resident", stored: false));
            writer.AddDocument(document);
            writer.Commit();
        }

        var searcher = new IndexSearcher(directory, new IndexSearcherConfig
        {
            EnableQueryCache = false,
            MaxCachedSegmentReaders = 8,
        });
        var postings = searcher.GetSegmentReaders()[0]
            .GetPostingsEnumWithPositions("body\0resident");
        Assert.True(postings.MoveNext());
        Assert.Equal(2, postings.GetCurrentPositions().Length);

        try
        {
            searcher.Dispose();
            postings.Reset();
            Assert.True(postings.MoveNext());
            Assert.Equal(2, postings.GetCurrentPositions().Length);
            if (OperatingSystem.IsLinux())
                Assert.True(HasMappedFiles(_path), "The cursor must keep its segment mapped.");
        }
        finally
        {
            postings.Dispose();
        }

        // The cursor was the last user, so the files are let go: Windows would refuse to delete a mapped one.
        if (OperatingSystem.IsLinux())
            Assert.False(HasMappedFiles(_path), "The segment is still mapped after its last cursor is gone.");
        Directory.Delete(_path, recursive: true);

        static bool HasMappedFiles(string directory)
            => File.ReadLines("/proc/self/maps").Any(line => line.Contains(directory, StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Index Searcher: Eviction Preserves Query Results Scores Fields DocValues Vectors And Deletions")]
    public void Eviction_AcrossQueryFamilies_PreservesResultsAndValues()
    {
        Directory.CreateDirectory(_path);
        using var directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            MaxBufferedDocs = 3,
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = false,
        }))
        {
            for (int i = 0; i < 9; i++)
            {
                var document = new LeanDocument();
                string body = (i % 3) switch
                {
                    0 => "alpha beta",
                    1 => "alpha gamma",
                    _ => "delta",
                };
                document.Add(new TextField("body", body, stored: true));
                document.Add(new StringField("category", "group", stored: true));
                document.Add(new NumericField("price", i, stored: true));
                document.Add(new VectorField("vector", new ReadOnlyMemory<float>([1f, i / 10f])));
                writer.AddDocument(document);
            }
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("body", "delta"));
            writer.Commit();
        }

        using var bounded = new IndexSearcher(directory, new IndexSearcherConfig
        {
            MaxCachedSegmentReaders = 1,
            ParallelSearch = false,
        });
        using var retained = new IndexSearcher(directory, new IndexSearcherConfig
        {
            MaxCachedSegmentReaders = 16,
            ParallelSearch = false,
        });

        Query[] queries =
        [
            new TermQuery("body", "alpha"),
            new PhraseQuery("body", "alpha", "beta"),
            new WildcardQuery("body", "*pha*"),
            new FuzzyQuery("body", "alpa"),
            new RegexpQuery("body", "alp.*"),
            new BooleanQuery.Builder()
                .Add(new TermQuery("category", "group"), Occur.Must)
                .Add(new WildcardQuery("body", "*alpha*"), Occur.Must)
                .Build(),
            new RangeQuery("price", 2, 7),
            new FunctionScoreQuery(new TermQuery("body", "alpha"), "price", ScoreMode.Multiply),
            new VectorQuery("vector", [1f, 0f], topK: 5),
            new TermQuery("body", "delta"),
        ];

        // Documents 2, 5 and 8 are deleted, so six hold "alpha", three "alpha beta", and four a price from 2 to 7.
        int[] expectedHits = [6, 3, 6, 6, 6, 6, 4, 6, 5, 0];
        for (int i = 0; i < queries.Length; i++)
        {
            var expected = retained.Search(queries[i], 20, TestContext.Current.CancellationToken);
            Assert.Equal(expectedHits[i], expected.TotalHits);
            AssertTopDocsEqual(expected, bounded.Search(queries[i], 20, TestContext.Current.CancellationToken));
        }

        for (int docId = 0; docId < 9; docId++)
            Assert.Equal(retained.GetStoredFields(docId), bounded.GetStoredFields(docId));

        var retainedReaders = retained.GetSegmentReaders();
        var boundedReaders = bounded.GetSegmentReaders();
        for (int segment = 0; segment < retainedReaders.Count; segment++)
        {
            for (int docId = 0; docId < retainedReaders[segment].MaxDoc; docId++)
            {
                bool expectedFound = retainedReaders[segment].TryGetNumericValue("price", docId, out double expected);
                bool actualFound = boundedReaders[segment].TryGetNumericValue("price", docId, out double actual);
                Assert.Equal(expectedFound, actualFound);
                Assert.Equal(expected, actual);
            }
        }

        Assert.True(bounded.LoadedSegmentReaderCount > bounded.GetSegmentReaders().Count);
        Assert.InRange(bounded.CachedSegmentReaderCount, 0, 1);
    }

    private static void AssertTopDocsEqual(TopDocs expected, TopDocs actual)
    {
        Assert.Equal(expected.TotalHits, actual.TotalHits);
        Assert.Equal(expected.ScoreDocs.Length, actual.ScoreDocs.Length);
        for (int i = 0; i < expected.ScoreDocs.Length; i++)
        {
            Assert.Equal(expected.ScoreDocs[i].DocId, actual.ScoreDocs[i].DocId);
            Assert.Equal(expected.ScoreDocs[i].Score, actual.ScoreDocs[i].Score);
        }
    }

    private static async Task WaitUntilRejectedAsync(Func<IDisposable> acquire)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            timeout.Token, TestContext.Current.CancellationToken);
        while (true)
        {
            try
            {
                acquire().Dispose();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            await Task.Delay(1, cancellation.Token);
        }
    }

    [Fact(DisplayName = "Index Searcher: Old Snapshot Survives Merge From Separate Directory Instance")]
    public void OldSnapshot_SeparateWriterCompacts_RemainsCorrectUntilReleased()
    {
        Directory.CreateDirectory(_path);
        using (var indexingDirectory = new MMapDirectory(_path))
        using (var writer = new IndexWriter(indexingDirectory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            MaxBufferedDocs = 1,
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = false,
        }))
        {
            for (int i = 0; i < 8; i++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", "stable", stored: true));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var readerDirectory = new MMapDirectory(_path);
        var oldSearcher = new IndexSearcher(readerDirectory, new IndexSearcherConfig
        {
            MaxCachedSegmentReaders = 2,
        });
        var oldSegmentIds = oldSearcher.GetSegmentReaders()
            .Select(static reader => reader.Info.SegmentId)
            .ToArray();
        var expected = oldSearcher.Search(new TermQuery("body", "stable"), 20, TestContext.Current.CancellationToken);

        using (var writerDirectory = new MMapDirectory(_path))
        using (var writer = new IndexWriter(writerDirectory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            DurableCommits = false,
        }))
        {
            writer.Compact();
        }

        Assert.Equal(8, oldSearcher.Search(new TermQuery("body", "stable"), 20, TestContext.Current.CancellationToken).TotalHits);
        Assert.All(oldSegmentIds, id => Assert.True(File.Exists(Path.Combine(_path, id + ".seg"))));
        using (var refreshed = new IndexSearcher(new MMapDirectory(_path)))
            AssertTopDocsEqual(
                expected,
                refreshed.Search(new TermQuery("body", "stable"), 20, TestContext.Current.CancellationToken));

        oldSearcher.Dispose();
        Assert.All(oldSegmentIds, id => Assert.False(File.Exists(Path.Combine(_path, id + ".seg"))));
    }

    public void Dispose()
    {
        try { Directory.Delete(_path, recursive: true); }
        catch { }
    }
}
