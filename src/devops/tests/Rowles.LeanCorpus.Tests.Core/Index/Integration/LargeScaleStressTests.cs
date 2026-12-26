using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Large-scale stress tests: 100K document indexing, segment merging behavior,
/// performance characteristics under high load, and memory-mapped file scalability.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class LargeScaleStressTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public LargeScaleStressTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    // ── Index 100K documents ───────────────────────────────────────────────

    /// <summary>
    /// Verifies the Index 20 K Docs: All Searchable scenario.
    /// </summary>
    [Fact(DisplayName = "Index 20 K Docs: All Searchable")]
    public void Index20KDocs_AllSearchable()
    {
        // Arrange — 20K is enough to exercise multi-segment merge without taking minutes
        var dir = new MMapDirectory(SubDir("index_20k"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 10_000 };
        const int totalDocs = 20_000;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < totalDocs; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"document {i} with content"));
                doc.Add(new StringField("id", i.ToString()));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        stopwatch.Stop();
        _output.WriteLine($"Indexing completed in {stopwatch.ElapsedMilliseconds:N0}ms ({totalDocs / stopwatch.Elapsed.TotalSeconds:N0} docs/sec)");

        // Assert - Verify documents are searchable (use modest topN)
        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "document"), topN: totalDocs + 1, cancellationToken: TestContext.Current.CancellationToken);

        _output.WriteLine($"Search returned {results.TotalHits:N0} hits");
        Assert.Equal(totalDocs, results.TotalHits);
        Assert.Equal(Enumerable.Range(0, totalDocs), results.ScoreDocs.Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], System.Globalization.CultureInfo.InvariantCulture)).Order());
    }

    // ── Merge after many small segments ────────────────────────────────────

    /// <summary>
    /// Verifies the Merge After Many Small Segments: Preserves All Docs scenario.
    /// </summary>
    [Fact(DisplayName = "Merge After Many Small Segments: Preserves All Docs")]
    public void MergeAfterManySmallSegments_PreservesAllDocs()
    {
        // Arrange — small buffer forces multiple segments, exercising merge
        var dir = new MMapDirectory(SubDir("merge_small_segments"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 500 };
        const int totalDocs = 2_000;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < totalDocs; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"segment document {i}"));
                doc.Add(new StringField("id", i.ToString()));
                doc.Add(new NumericField("sequence", i));
                writer.AddDocument(doc);
            }
            writer.Commit();
            Assert.True(writer.CommittedSegments.Count >= 4);
            writer.ForceMerge(1);
        }

        stopwatch.Stop();
        _output.WriteLine($"Indexing with small segments completed in {stopwatch.ElapsedMilliseconds:N0}ms");

        var segmentFiles = Directory.GetFiles(dir.DirectoryPath, "*.pos");
        _output.WriteLine($"Found {segmentFiles.Length} postings files (indicating segments)");

        // Assert - all documents searchable after merge
        using var searcher = new IndexSearcher(dir);

        var allDocsResults = searcher.Search(new TermQuery("body", "segment"), topN: totalDocs + 1, cancellationToken: TestContext.Current.CancellationToken);
        _output.WriteLine($"Search for 'segment' returned {allDocsResults.TotalHits:N0} hits");
        Assert.Equal(totalDocs, allDocsResults.TotalHits);
        Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(Enumerable.Range(0, totalDocs), allDocsResults.ScoreDocs.Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], System.Globalization.CultureInfo.InvariantCulture)).Order());

        var specificResults = searcher.Search(new TermQuery("body", "1500"), topN: 10, cancellationToken: TestContext.Current.CancellationToken);
        _output.WriteLine($"Search for '1500' returned {specificResults.TotalHits:N0} hits");
        Assert.Equal("1500", searcher.GetStoredFields(Assert.Single(specificResults.ScoreDocs).DocId)["id"][0]);

        var rangeResults = searcher.Search(new RangeQuery("sequence", 0, totalDocs - 1), topN: totalDocs + 1, cancellationToken: TestContext.Current.CancellationToken);
        _output.WriteLine($"Range query [0, {totalDocs - 1}] returned {rangeResults.TotalHits:N0} hits");
        Assert.Equal(totalDocs, rangeResults.TotalHits);

        var sampleDoc = searcher.GetStoredFields(allDocsResults.ScoreDocs[0].DocId);
        Assert.Contains("id", sampleDoc.Keys);
        Assert.Contains("sequence", sampleDoc.Keys);
        _output.WriteLine($"Sample doc id={sampleDoc["id"][0]}, sequence={sampleDoc["sequence"][0]}");
        _output.WriteLine("✓ All documents searchable after merge policy applied");
    }
}
