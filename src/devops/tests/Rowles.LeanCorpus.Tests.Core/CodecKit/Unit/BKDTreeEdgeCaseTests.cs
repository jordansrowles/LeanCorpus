using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// BKD tree edge case tests: numeric field indexing and range queries,
/// testing boundary conditions, duplicate values, empty ranges, and negative numbers.
/// BKD (Block KD-Tree) is used internally for efficient numeric range queries.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class BKDTreeEdgeCaseTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public BKDTreeEdgeCaseTests(TestDirectoryFixture fixture, ITestOutputHelper output)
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

    // ── All same value ──────────────────────────────────────────────────────

    [Fact(DisplayName = "All Same Value: Range Query Finds All")]
    public void AllSameValue_RangeQueryFindsAll()
    {
        using var searcher = Index("bkd_same_value", [.. Enumerable.Repeat(42.0, 1500)]);

        int[] all = [.. Enumerable.Range(0, 1500)];
        searcher.AssertFinds(new RangeQuery("value", 40, 45), all);
        searcher.AssertFinds(new RangeQuery("value", 42, 42), all);
        searcher.AssertFinds(new RangeQuery("value", 42.1, 45));
        searcher.AssertFinds(new RangeQuery("value", 40, 41.9));
    }

    // ── Empty range ─────────────────────────────────────────────────────────

    [Fact(DisplayName = "Empty Range: Returns No Results")]
    public void EmptyRange_ReturnsNoResults()
    {
        // Arrange
        var dir = new MMapDirectory(SubDir("bkd_empty_range"));
        const int docCount = 100;

        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 1; i <= docCount; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new NumericField("price", i)); // Prices from 1 to 100
                doc.Add(new StringField("id", i.ToString()));
                doc.Add(new TextField("body", $"item {i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        _output.WriteLine($"Indexed {docCount} documents with prices 1 to {docCount}");

        // Act - Query for range outside all values
        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new RangeQuery("price", 200.0, 300.0), topN: 10, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        _output.WriteLine($"RangeQuery [200.0, 300.0] returned {results.TotalHits} hits");
        Assert.Equal(0, results.TotalHits);
        Assert.Empty(results.ScoreDocs);

        // Also test range below all values
        var resultsBelow = searcher.Search(new RangeQuery("price", -100.0, 0.0), topN: 10, cancellationToken: TestContext.Current.CancellationToken);
        _output.WriteLine($"RangeQuery [-100.0, 0.0] returned {resultsBelow.TotalHits} hits");
        Assert.Equal(0, resultsBelow.TotalHits);

        _output.WriteLine("✓ Range queries outside data range correctly return zero results");
    }

    // ── Single point range ──────────────────────────────────────────────────

    [Fact(DisplayName = "Single Point Range: Finds Exact Match")]
    public void SinglePointRange_FindsExactMatch()
    {
        // Arrange
        var dir = new MMapDirectory(SubDir("bkd_single_point"));
        const int docCount = 100;
        const int targetPrice = 50;

        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 1; i <= docCount; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new NumericField("price", i)); // Prices from 1 to 100
                doc.Add(new StringField("id", i.ToString()));
                doc.Add(new TextField("body", $"product {i}"));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        _output.WriteLine($"Indexed {docCount} documents with prices 1 to {docCount}");

        // Act - Query for exact single value (min == max)
        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new RangeQuery("price", targetPrice, targetPrice), topN: 10, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        _output.WriteLine($"RangeQuery [{targetPrice}, {targetPrice}] (single point) returned {results.TotalHits} hits");
        Assert.Equal(1, results.TotalHits);
        Assert.Single(results.ScoreDocs);

        // Verify it's the correct document
        var stored = searcher.GetStoredFields(results.ScoreDocs[0].DocId);
        _output.WriteLine($"Found document: id={stored["id"][0]}, price={stored["price"][0]}");
        Assert.Equal(targetPrice.ToString(), stored["id"][0]);
        Assert.Equal(targetPrice.ToString(), stored["price"][0]);

        // Test with a value that doesn't exist
        var noResults = searcher.Search(new RangeQuery("price", 50.5, 50.5), topN: 10, cancellationToken: TestContext.Current.CancellationToken);
        _output.WriteLine($"RangeQuery [50.5, 50.5] (non-existent point) returned {noResults.TotalHits} hits");
        Assert.Equal(0, noResults.TotalHits);

        _output.WriteLine("✓ Single-point range query works for exact matching");
    }

    // ── Negative values ─────────────────────────────────────────────────────

    [Fact(DisplayName = "Negative Values: Handled Correctly")]
    public void NegativeValues_HandledCorrectly()
    {
        using var searcher = Index("bkd_negative", 20, -10, 5, 0, -5, 10, -20);

        searcher.AssertFinds(new RangeQuery("value", -20, 0), 1, 3, 4, 6);
        searcher.AssertFinds(new RangeQuery("value", -20, -0.1), 1, 4, 6);
        searcher.AssertFinds(new RangeQuery("value", -5, 10), 2, 3, 4, 5);
        searcher.AssertFinds(new RangeQuery("value", -100, 100), 0, 1, 2, 3, 4, 5, 6);
        Assert.Equal(["-20"], searcher.Stored(new RangeQuery("value", -100, -11), "value"));
    }

    // ── Mixed precision values ──────────────────────────────────────────────

    [Fact(DisplayName = "Mixed Precision Values: Range Query Correct")]
    public void MixedPrecisionValues_RangeQueryCorrect()
    {
        using var searcher = Index("bkd_precision", 1000, 0.1, 100, 0.5, 10, 1, 3, 1.5, 2.5, 2);

        searcher.AssertFinds(new RangeQuery("value", 1, 3), 5, 6, 7, 8, 9);
        searcher.AssertFinds(new RangeQuery("value", 0, 1), 1, 3, 5);
        searcher.AssertFinds(new RangeQuery("value", 10, 1000), 0, 2, 4);
    }

    // ── Boundary inclusive behavior ─────────────────────────────────────────

    [Fact(DisplayName = "Range Boundaries: Are Inclusive")]
    public void RangeBoundaries_AreInclusive()
    {
        // Arrange
        var dir = new MMapDirectory(SubDir("bkd_boundaries"));
        var values = new[] { 10.0, 20.0, 30.0, 40.0, 50.0 };

        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            for (int i = 0; i < values.Length; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new NumericField("value", values[i]));
                doc.Add(new StringField("id", i.ToString()));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(dir);

        // Act & Assert - Verify both boundaries are inclusive
        var results = searcher.Search(new RangeQuery("value", 20.0, 40.0), topN: 10, cancellationToken: TestContext.Current.CancellationToken);
        _output.WriteLine($"RangeQuery [20.0, 40.0] returned {results.TotalHits} hits");
        Assert.Equal(3, results.TotalHits); // Should include 20.0, 30.0, 40.0

        // Verify the actual values
        var docValues = new List<double>();
        foreach (var scoreDoc in results.ScoreDocs)
        {
            var stored = searcher.GetStoredFields(scoreDoc.DocId);
            var value = double.Parse(stored["value"][0]);
            docValues.Add(value);
            _output.WriteLine($"  Found doc with value={value}");
        }

        Assert.Contains(20.0, docValues);
        Assert.Contains(30.0, docValues);
        Assert.Contains(40.0, docValues);

        _output.WriteLine("✓ Range query boundaries are inclusive on both ends");
    }

    private IndexSearcher Index(string name, params double[] values)
    {
        var directory = new MMapDirectory(SubDir(name));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            foreach (double value in values)
            {
                var document = new LeanDocument();
                document.Add(new NumericField("value", value));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        return new IndexSearcher(directory);
    }
}
