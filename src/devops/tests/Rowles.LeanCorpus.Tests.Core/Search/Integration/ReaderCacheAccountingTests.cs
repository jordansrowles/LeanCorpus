using System.Globalization;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Retained-usage accounting when nested leases skip their own refresh: usage gained while a
/// state is leased is measured when its last lease is released, limits are then enforced by
/// eviction, and concurrent acquire and release lose no refresh.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class ReaderCacheAccountingTests : IClassFixture<TestDirectoryFixture>
{
    private const int DocumentCount = 2_000;

    private readonly TestDirectoryFixture _fixture;

    public ReaderCacheAccountingTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Reader Cache: Usage Gained Under Nested Leases Is Counted At The Last Release")]
    public void ReaderCache_UsageGainedUnderNestedLeases_IsCountedAtLastRelease()
    {
        using var directory = Build("accounting_nested", segments: 1);
        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());

        // Hold an outer pin while queries load DocValues and stored fields: their own leases are
        // nested, so they do not refresh the estimate themselves.
        reader.WithQueryPin(searcher, static (_, s) =>
        {
            RunWorkload(s);
            return 0;
        });

        var afterPin = searcher.SegmentReaderCacheMetrics;
        Assert.True(afterPin.DocValuesBytes > 0, "DocValues loaded under the pin must be counted after its release");
        Assert.True(afterPin.StoredFieldsBytes > 0, "stored fields loaded under the pin must be counted after its release");

        // A searcher that does the same work without an outer pin measures the same usage.
        using var reference = new IndexSearcher(directory);
        RunWorkload(reference);
        Assert.Equal(reference.SegmentReaderCacheMetrics.RetainedBytes, afterPin.RetainedBytes);
    }

    [Fact(DisplayName = "Reader Cache: Byte Limit Evicts Once Nested Leases Are Released")]
    public void ReaderCache_ByteLimit_EvictsOnceNestedLeasesAreReleased()
    {
        using var directory = Build("accounting_limit", segments: 6);
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { MaxCachedSegmentReaderBytes = 16 * 1024 });
        var first = searcher.GetSegmentReaders()[0];

        var pinned = first.WithQueryPin(searcher, static (_, s) =>
        {
            RunWorkload(s);
            return s.SegmentReaderCacheMetrics;
        });

        var metrics = searcher.SegmentReaderCacheMetrics;
        Assert.True(pinned.EvictionCount > 0, "the other segments give way while one is pinned");
        Assert.True(metrics.EvictionCount > 0, "states over the byte limit must be evicted after their last release");
        Assert.True(metrics.RetainedBytes <= metrics.MaximumRetainedBytes,
            $"retained {metrics.RetainedBytes} of {metrics.MaximumRetainedBytes}");
        // With no room at all, only the pinned segment stays, and only as long as its pin.
        using var full = new IndexSearcher(directory, new IndexSearcherConfig { MaxCachedSegmentReaderBytes = 1 });
        Assert.Equal(1, full.GetSegmentReaders()[0].WithQueryPin(full, static (_, s) =>
        {
            RunWorkload(s);
            return s.SegmentReaderCacheMetrics.EntryCount;
        }));
        Assert.Equal(0, full.SegmentReaderCacheMetrics.EntryCount);
        Assert.Equal(0, full.SegmentReaderCacheMetrics.RetainedBytes);
    }

    [Fact(DisplayName = "Reader Cache: An Index Whose Mapped Files Exceed The Byte Limit Is Not Evicted")]
    public void ReaderCache_MappedFilesOverByteLimit_AreNotEvicted()
    {
        // A small vocabulary keeps the held dictionary small while postings with positions and
        // stored text make the mapped files several times larger than the limit.
        const int documents = 1_200;
        string path = Path.Combine(_fixture.Path, "accounting_mapped_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DefaultAnalyser = new WhitespaceAnalyser(),
            MaxBufferedDocs = documents / 4,
            MergePolicy = NoMergePolicy.Instance
        }))
        {
            var random = new Random(4021); // NOSONAR S2245: fixed seed for a reproducible corpus
            for (int i = 0; i < documents; i++)
            {
                string body = "common " + string.Join(' ', Enumerable.Range(0, 400)
                    .Select(_ => "w" + random.Next(300).ToString(CultureInfo.InvariantCulture)));
                var document = new LeanDocument();
                document.Add(new TextField("body", body, stored: true));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig
        {
            EnableQueryCache = false,
            MaxCachedSegmentReaderBytes = 512 * 1024
        });
        int segments = searcher.GetSegmentReaders().Count;
        Assert.True(segments > 1, "the corpus must span several segments");
        for (int round = 0; round < 5; round++)
        {
            var results = searcher.Search(new TermQuery("body", "common"), 3, TestContext.Current.CancellationToken);
            Assert.Equal(documents, results.TotalHits);
            foreach (var hit in results.ScoreDocs)
                Assert.NotEmpty(searcher.GetStoredFields(hit.DocId)["body"]);
        }

        var metrics = searcher.SegmentReaderCacheMetrics;
        Assert.Equal(0, metrics.EvictionCount);
        Assert.True(metrics.MappedFileBytes > 2 * metrics.MaximumRetainedBytes,
            $"mapped files {metrics.MappedFileBytes} must exceed the {metrics.MaximumRetainedBytes} limit");
        Assert.Equal(segments, metrics.EntryCount);
        Assert.True(metrics.PostingsAndTermsBytes > 0, "the remembered term lookups must be weighed");
        long dictionaries = Directory.GetFiles(directory.DirectoryPath, "*.dic").Sum(static file => new FileInfo(file).Length);
        Assert.True(metrics.PostingsAndTermsBytes < dictionaries, "the term dictionaries are read from the mapped files");
        Assert.True(metrics.StoredFieldsBytes > 0, "cached stored-field blocks must still be weighed");
        Assert.True(metrics.RetainedBytes <= metrics.MaximumRetainedBytes,
            $"retained {metrics.RetainedBytes} of {metrics.MaximumRetainedBytes}");
    }

    [Fact(DisplayName = "Reader Cache: Held DocValues Tables Are Weighed Without Their Mapped Files")]
    public void ReaderCache_HeldDocValuesTables_AreWeighed()
    {
        using var directory = Build("accounting_docvalues", segments: 1);
        using var searcher = new IndexSearcher(directory);
        RunWorkload(searcher);

        // The sorted-set column holds one start per document and one ordinal per value.
        var metrics = searcher.SegmentReaderCacheMetrics;
        // The tables of these documents weigh about 450,000 bytes, and their mapped files 217,000 more.
        Assert.InRange(metrics.DocValuesBytes, 1, 550_000);
        Assert.True(metrics.DocValuesBytes >= DocumentCount * 3L * sizeof(int),
            $"held DocValues bytes {metrics.DocValuesBytes} must include the sorted-set arrays");
        Assert.True(metrics.MappedFileBytes > 0, "mapped files must be reported");
    }

    [Fact(DisplayName = "Reader Cache: Field lengths and remembered words are weighed")]
    public void ReaderCache_LengthsAndWords_AreWeighed()
    {
        string path = Path.Combine(_fixture.Path, "accounting_lengths_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            for (int i = 0; i < DocumentCount; i++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", "York " + string.Join(' ', Enumerable.Repeat("Leeds", i % 7))));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        long files = Directory.GetFiles(directory.DirectoryPath)
            .Where(static file => Path.GetExtension(file) is ".nrm" or ".fln").Sum(static file => new FileInfo(file).Length);

        searcher.Search(new TermQuery("body", "missing"), 1);
        var one = searcher.SegmentReaderCacheMetrics;
        for (int i = 0; i < 2_000; i++)
            searcher.Search(new TermQuery("body", $"missing{i}"), 1);
        Assert.Equal(DocumentCount, searcher.Search(new TermQuery("body", "york"), 1).TotalHits);
        var many = searcher.SegmentReaderCacheMetrics;

        // Of the many words, only as many as the cache holds.
        Assert.Equal(192, one.PostingsAndTermsBytes);
        Assert.Equal(192 * 1_024, many.PostingsAndTermsBytes);
        // A byte and a length for each document.
        Assert.True(many.NormsAndLengthsBytes >= files + (DocumentCount * (sizeof(byte) + sizeof(int))),
            $"{many.NormsAndLengthsBytes} bytes, of which files {files}");
    }

    [Fact(DisplayName = "Reader Cache: Concurrent Leases Lose No Refresh")]
    public async Task ReaderCache_ConcurrentLeases_LoseNoRefresh()
    {
        using var directory = Build("accounting_concurrent", segments: 4);
        using var concurrent = new IndexSearcher(directory);
        var tasks = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
        {
            for (int round = 0; round < 5; round++)
                RunWorkload(concurrent);
        }, TestContext.Current.CancellationToken)).ToArray();
        await Task.WhenAll(tasks);

        using var sequential = new IndexSearcher(directory);
        RunWorkload(sequential);

        var concurrentMetrics = concurrent.SegmentReaderCacheMetrics;
        var sequentialMetrics = sequential.SegmentReaderCacheMetrics;
        Assert.True(sequentialMetrics.EntryCount == 4 && sequentialMetrics.DocValuesBytes > 0 && sequentialMetrics.StoredFieldsBytes > 0);
        Assert.Equal(sequentialMetrics.EntryCount, concurrentMetrics.EntryCount);
        Assert.Equal(sequentialMetrics.DocValuesBytes, concurrentMetrics.DocValuesBytes);
        Assert.Equal(sequentialMetrics.StoredFieldsBytes, concurrentMetrics.StoredFieldsBytes);
        Assert.Equal(sequentialMetrics.RetainedBytes, concurrentMetrics.RetainedBytes);
    }

    // Facets (sorted-set DocValues), a numeric aggregation (sorted-numeric DocValues) and stored
    // fields for the top hits.
    private static void RunWorkload(IndexSearcher searcher)
    {
        var query = new TermQuery("kind", "doc");
        var (_, facets) = searcher.SearchWithFacets(query, 10, "topic");
        Assert.NotEmpty(Assert.Single(facets).Buckets);
        var (results, aggregations) = searcher.SearchWithAggregations(query, 10, new AggregationRequest("price", "price"));
        Assert.Equal(DocumentCount, Assert.Single(aggregations).Count);
        foreach (var hit in results.ScoreDocs)
            Assert.NotEmpty(searcher.GetStoredFields(hit.DocId)["id"]);
    }

    private MMapDirectory Build(string name, int segments)
    {
        string path = Path.Combine(_fixture.Path, name + "_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            MaxBufferedDocs = (int)Math.Ceiling(DocumentCount / (double)segments),
            MergePolicy = NoMergePolicy.Instance
        });
        for (int i = 0; i < DocumentCount; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", i.ToString(CultureInfo.InvariantCulture), stored: true));
            document.Add(new StringField("kind", "doc"));
            document.Add(new StringField("topic", "topic" + (i % 17).ToString(CultureInfo.InvariantCulture)));
            document.Add(new StringField("topic", "topic" + ((i + 5) % 17).ToString(CultureInfo.InvariantCulture)));
            document.Add(new NumericField("price", i * 0.75));
            writer.AddDocument(document);
        }
        writer.Commit();
        return directory;
    }
}
