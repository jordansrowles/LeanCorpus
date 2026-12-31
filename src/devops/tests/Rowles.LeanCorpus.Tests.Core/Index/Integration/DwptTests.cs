using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Tests for construction-time DWPT configuration and normal concurrent indexing.
/// Verifies that the DWPT pool correctly partitions work across threads,
/// that ordinary document addition preserves correctness, and that
/// commit flushes all per-thread buffers to disk.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class DwptTests
{
    private static LeanDocument CreateDocument(int i)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("body", $"document number {i}"));
        doc.Add(new StringField("id", i.ToString()));
        return doc;
    }

    private static LeanDocument CreateBinaryDocument(int i)
    {
        var doc = CreateDocument(i);
        doc.Add(new BinaryField("payload", System.Text.Encoding.UTF8.GetBytes($"payload-{i}")));
        return doc;
    }

    [Fact(DisplayName = "DWPT Pool: Construction Uses Configured Indexing Concurrency")]
    public void DwptPool_Construction_UsesConfiguredIndexingConcurrency()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            using var writer = new IndexWriter(new MMapDirectory(dir), new IndexWriterConfig
            {
                Schema = FieldUsageSchemas.SortAndFacet,
                IndexingConcurrency = 3,
                MaxBufferedDocs = 100,
            });

            Assert.Equal(3, writer.ResolvedIndexingConcurrency);
            Assert.Equal(3, writer.DwptPool!.Length);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Verifies ordinary document indexing uses the constructed DWPT pool.
    /// </summary>
    [Fact(DisplayName = "DWPT Pool: Ordinary Single Thread Indexes Correctly")]
    public void DwptPool_OrdinarySingleThread_IndexesCorrectly()
    {
        // Arrange
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            var mmap = new MMapDirectory(dir);
            var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, IndexingConcurrency = 1, MaxBufferedDocs = 500 };
            using var writer = new IndexWriter(mmap, config);

            // Act
            for (int i = 0; i < 100; i++)
            {
                writer.AddDocument(CreateDocument(i));
            }

            writer.Commit();

            // Assert
            using var searcher = new IndexSearcher(mmap);
            var results = searcher.Search(new TermQuery("body", "document"), topN: 200, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(100, results.TotalHits);
            AssertEachDocumentOnce(searcher, results, 100);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Verifies the DWPT Pool: Multi Thread Indexes Correctly scenario.
    /// </summary>
    [Fact(DisplayName = "DWPT Pool: Multi Thread Indexes Correctly")]
    public void DwptPool_MultiThread_IndexesCorrectly()
    {
        // Arrange
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            var mmap = new MMapDirectory(dir);
            var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, IndexingConcurrency = 4, MaxBufferedDocs = 5000 };
            using var writer = new IndexWriter(mmap, config);

            writer.AddDocumentsConcurrent(Enumerable.Range(0, 1000).Select(CreateDocument).ToArray());

            writer.Commit();

            // Assert — every document should be searchable
            using var searcher = new IndexSearcher(mmap);
            var results = searcher.Search(new TermQuery("body", "document"), topN: 1500, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1000, results.TotalHits);
            AssertEachDocumentOnce(searcher, results, 1000);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Verifies the DWPT Pool: Concurrent Batch Indexes Correctly scenario.
    /// </summary>
    [Fact(DisplayName = "DWPT Pool: Concurrent Batch Indexes Correctly")]
    public void DwptPool_ConcurrentBatch_IndexesCorrectly()
    {
        // Arrange
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            var mmap = new MMapDirectory(dir);
            var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MaxBufferedDocs = 1000 };
            using var writer = new IndexWriter(mmap, config);

            var docs = new List<LeanDocument>(500);
            for (int i = 0; i < 500; i++)
            {
                docs.Add(CreateDocument(i));
            }

            // Act — batch concurrent addition
            writer.AddDocumentsConcurrent(docs);
            writer.Commit();

            // Assert — all 500 documents should be searchable
            using var searcher = new IndexSearcher(mmap);
            var results = searcher.Search(new TermQuery("body", "document"), topN: 600, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(500, results.TotalHits);
            AssertEachDocumentOnce(searcher, results, 500);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(DisplayName = "DWPT Pool: Concurrent Batch Preserves Binary Doc Values Per Document")]
    public void DwptPool_ConcurrentBatch_PreservesBinaryDocValuesPerDocument()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            var mmap = new MMapDirectory(dir);
            using var writer = new IndexWriter(mmap, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MaxBufferedDocs = 1000 });
            var docs = Enumerable.Range(0, 64).Select(CreateBinaryDocument).ToArray();

            writer.AddDocumentsConcurrent(docs);
            writer.Commit();

            using var searcher = new IndexSearcher(mmap);
            Assert.Equal(64, searcher.GetSegmentReaders().Sum(static reader => reader.MaxDoc));
            foreach (var reader in searcher.GetSegmentReaders())
            {
                for (int docId = 0; docId < reader.MaxDoc; docId++)
                {
                    var storedId = reader.GetStoredFields(docId)["id"][0];

                    // Stored strings are retrieved from stored fields only; they are not mirrored into doc values.
                    Assert.False(reader.TryGetBinaryDocValues("id", docId, out _));

                    Assert.True(reader.TryGetBinaryDocValues("payload", docId, out var payloadValues));
                    var payloadValue = Assert.Single(payloadValues);
                    Assert.Equal($"payload-{storedId}", System.Text.Encoding.UTF8.GetString(payloadValue));
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(DisplayName = "DWPT Pool: Concurrent Batch Uses RAM Threshold Flush")]
    public void DwptPool_ConcurrentBatch_UsesRamThresholdFlush()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            var mmap = new MMapDirectory(dir);
            using var writer = new IndexWriter(mmap, new IndexWriterConfig
            {
                Schema = FieldUsageSchemas.SortAndFacet,
                MaxBufferedDocs = 10_000,
                RamBufferSizeMB = 0.001
            });
            string largeValue = new('x', 4096);
            var docs = Enumerable.Range(0, 16)
                .Select(i =>
                {
                    var doc = CreateDocument(i);
                    doc.Add(new StoredField("blob", largeValue));
                    return doc;
                })
                .ToArray();

            writer.AddDocumentsConcurrent(docs);

            Assert.NotEmpty(Directory.GetFiles(dir, "*.seg"));

            // The same documents stay in memory when there is room for them.
            string roomy = Path.Combine(dir, "roomy");
            Directory.CreateDirectory(roomy);
            using var other = new IndexWriter(new MMapDirectory(roomy), new IndexWriterConfig { MaxBufferedDocs = 10_000, RamBufferSizeMB = 64 });
            other.AddDocumentsConcurrent(docs);
            Assert.Empty(Directory.GetFiles(roomy, "*.seg"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Regression for 4.0.0: once the shared memory budget was reached while a flush was in
    /// flight, every concurrent producer detached its own near-empty DWPT after each wait,
    /// so segments decayed to a single document. A budget-triggered flush now detaches the
    /// largest DWPT and leaves small ones to grow while flush bytes are pending.
    /// </summary>
    [Fact(DisplayName = "DWPT Pool: Concurrent Producers Over Budget Do Not Flush Near-Empty Segments", Timeout = 60_000)]
    public void DwptPool_ConcurrentProducersOverBudget_DoNotFlushNearEmptySegments()
    {
        const int producers = 4;
        const int documentsPerProducer = 2_000;
        const int nearEmptyDocCount = 16;
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            var mmap = new MMapDirectory(dir);
            var config = new IndexWriterConfig
            {
                Schema = FieldUsageSchemas.SortAndFacet,
                IndexingConcurrency = producers,
                RamBufferSizeMB = 4,
                MaxBufferedDocs = 0,
                MergePolicy = NoMergePolicy.Instance,
                // Physical flushes slower than ingestion keep flush bytes pending: the
                // condition under which 4.0.0 flushed a near-empty DWPT after every wait.
            };

            IReadOnlyList<SegmentInfo> segments;
            using (var writer = new IndexWriter(mmap, config))
            {
                using var hooks = new WriterTestHooks(writer)
                {
                    PhysicalFlushStarted = () => Thread.Sleep(5)
                };
                Parallel.For(0, producers, new ParallelOptions { MaxDegreeOfParallelism = producers }, producer =>
                {
                    for (int i = 0; i < documentsPerProducer; i++)
                        writer.AddDocument(CreateBudgetDocument(producer * documentsPerProducer + i));
                });
                writer.Commit();
                segments = writer.GetNrtSegments();
            }

            Assert.Equal(producers * documentsPerProducer, segments.Sum(static segment => segment.DocCount));
            Assert.True(segments.Count > producers, $"Expected budget-triggered flushes, got {segments.Count} segments.");
            // Commit flushes whatever each DWPT still holds, and a budget flush with nothing in
            // flight may take a DWPT that has only just been refilled, so a few small segments
            // per DWPT are legitimate. 4.0.0 produced hundreds of single-document segments here.
            int nearEmpty = segments.Count(static segment => segment.DocCount < nearEmptyDocCount);
            Assert.True(
                nearEmpty <= 2 * producers,
                $"{nearEmpty} of {segments.Count} segments hold fewer than {nearEmptyDocCount} documents " +
                $"(doc counts: {string.Join(", ", segments.Select(static segment => segment.DocCount))}).");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static LeanDocument CreateBudgetDocument(int i)
    {
        // Deterministic varied text: enough distinct terms and stored bytes to reach the budget.
        var words = new string[80];
        for (int w = 0; w < words.Length; w++)
            words[w] = "w" + ((i * 31 + w * 17) % 4_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var doc = new LeanDocument();
        doc.Add(new StringField("id", i.ToString(System.Globalization.CultureInfo.InvariantCulture), stored: true));
        doc.Add(new TextField("body", string.Join(' ', words), stored: true));
        return doc;
    }

    /// <summary>
    /// Verifies the DWPT: Estimated Ram Bytes Increases With Documents scenario.
    /// </summary>
    [Fact(DisplayName = "DWPT: Estimated Ram Bytes Increases With Documents")]
    public void Dwpt_EstimatedRamBytes_IncreasesWithDocuments()
    {
        // Arrange — create a DWPT directly (internal class, accessible via InternalsVisibleTo)
        var analyser = new StandardAnalyser();
        var dwpt = new DocumentsWriterPerThread(analyser, new Dictionary<string, IAnalyser>(), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });

        long baselineBytes = dwpt.EstimatedRamBytes;
        Assert.True(baselineBytes > 0);

        // Act — add 10 documents to the DWPT
        for (int i = 0; i < 10; i++)
        {
            dwpt.AddDocument(CreateDocument(i));
        }

        // Assert — RAM tracking should reflect buffered data
        Assert.True(dwpt.EstimatedRamBytes > baselineBytes,
            $"Expected retained RAM to grow beyond {baselineBytes}, but was {dwpt.EstimatedRamBytes}.");
        Assert.Equal(10, dwpt.DocCount);
    }

    /// <summary>
    /// Verifies the DWPT Pool: Commit Flushes All Buffers scenario.
    /// </summary>
    [Fact(DisplayName = "DWPT Pool: Commit Flushes All Buffers")]
    public void DwptPool_CommitFlushesAllBuffers()
    {
        // Arrange
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            var mmap = new MMapDirectory(dir);
            var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, IndexingConcurrency = 2, MaxBufferedDocs = 5000 };

            // While one thread is in the middle of a document, the other thread uses the other buffer.
            using var inDocument = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            config.DefaultAnalyser = new WaitingAnalyser(inDocument, release);
            using var writer = new IndexWriter(mmap, config);
            var waiting = Task.Run(() =>
            {
                var document = CreateDocument(0);
                document.Add(new TextField("note", "wait"));
                writer.AddDocument(document);
            });
            try
            {
                Assert.True(inDocument.Wait(TimeSpan.FromSeconds(30)));
                for (int i = 1; i < 200; i++)
                    writer.AddDocument(CreateDocument(i));
            }
            finally
            {
                release.Set();
            }

            Assert.True(waiting.Wait(TimeSpan.FromSeconds(30)));

            // Commit should flush all DWPT buffers to disk
            writer.Commit();

            // Assert — all documents from both DWPT slots should be indexed and searchable
            using var searcher = new IndexSearcher(mmap);
            var results = searcher.Search(new TermQuery("body", "document"), topN: 300, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(200, results.TotalHits);
            AssertEachDocumentOnce(searcher, results, 200);

            // One segment from each buffer.
            Assert.Equal([1, 199], searcher.GetSegmentReaders().Select(static reader => reader.MaxDoc).Order());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(DisplayName = "DWPT Pool: StoreTermVectors writes .tvd/.tvx")]
    public void DwptPool_StoreTermVectors_WritesTermVectorFiles()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);

        try
        {
            var config = new IndexWriterConfig
            {
                Schema = FieldUsageSchemas.SortAndFacet,
                StoreTermVectors = true,
                MaxBufferedDocs = 10,
                MergeThrottleSegments = 0
            };
            var mmap = new MMapDirectory(dir);
            using var writer = new IndexWriter(mmap, config);
            writer.AddDocument(CreateDocument(1));
            writer.Commit();

            // .tvd and .tvx should exist for segments written via DWPT flush.
            Assert.NotEmpty(Directory.GetFiles(dir, "*.tvd"));
            Assert.NotEmpty(Directory.GetFiles(dir, "*.tvx"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertEachDocumentOnce(IndexSearcher searcher, TopDocs results, int count)
        => Assert.Equal(Enumerable.Range(0, count), results.ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], System.Globalization.CultureInfo.InvariantCulture)).Order());

    /// <summary>Stops in the middle of the text "wait" until it may go on.</summary>
    private sealed class WaitingAnalyser(ManualResetEventSlim inDocument, ManualResetEventSlim release) : IThreadLocalAnalyser
    {
        private readonly StandardAnalyser _inner = new();

        public IAnalyser CreateThreadLocalAnalyser() => new WaitingAnalyser(inDocument, release);

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            if (input is "wait")
            {
                inDocument.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }

            _inner.Analyse(input, sink);
        }
    }
}
