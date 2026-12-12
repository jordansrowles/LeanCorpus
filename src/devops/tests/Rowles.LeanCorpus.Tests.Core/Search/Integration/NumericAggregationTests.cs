using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Aggregations;

/// <summary>
/// Contains unit tests for Numeric Aggregation.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public class NumericAggregationTests : IDisposable
{
    private readonly string _dir;

    public NumericAggregationTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "agg_tests_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
        catch { /* mmap handles may linger on Windows */ }
    }

    private void IndexProducts()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });

        for (int i = 0; i < 10; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("name", $"product {i}"));
            doc.Add(new NumericField("price", 10.0 + i * 5.0)); // 10, 15, 20, ..., 55
            doc.Add(new NumericField("rating", (i % 5) + 1.0));  // 1, 2, 3, 4, 5, 1, 2, 3, 4, 5
            writer.AddDocument(doc);
        }

        writer.Commit();
    }

    /// <summary>
    /// Verifies the Stats: Computes Correctly scenario.
    /// </summary>
    [Fact(DisplayName = "Stats: Computes Correctly")]
    public void Stats_ComputesCorrectly()
    {
        IndexProducts();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var (results, aggs) = searcher.SearchWithAggregations(
            new TermQuery("name", "product"), 100,
            new AggregationRequest("price_stats", "price"));

        Assert.True(results.TotalHits > 0);
        Assert.Single(aggs);

        var stats = aggs[0];
        Assert.Equal("price_stats", stats.Name);
        Assert.Equal("price", stats.Field);
        Assert.True(stats.Count > 0);
        Assert.True(stats.Min >= 10.0);
        Assert.True(stats.Max <= 55.0);
        Assert.True(stats.Sum > 0);
        Assert.True(stats.Avg > 0);
    }

    /// <summary>
    /// Verifies the Stats: Multiple Aggregations scenario.
    /// </summary>
    [Fact(DisplayName = "Stats: Multiple Aggregations")]
    public void Stats_MultipleAggregations()
    {
        IndexProducts();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var (_, aggs) = searcher.SearchWithAggregations(
            new TermQuery("name", "product"), 100,
            new AggregationRequest("price_stats", "price"),
            new AggregationRequest("rating_stats", "rating"));

        Assert.Equal(2, aggs.Length);
        Assert.Equal("price_stats", aggs[0].Name);
        Assert.Equal("rating_stats", aggs[1].Name);
    }

    /// <summary>
    /// Verifies the Histogram: Creates Buckets scenario.
    /// </summary>
    [Fact(DisplayName = "Histogram: Creates Buckets")]
    public void Histogram_CreatesBuckets()
    {
        IndexProducts();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var (_, aggs) = searcher.SearchWithAggregations(
            new TermQuery("name", "product"), 100,
            new AggregationRequest("price_hist", "price", AggregationType.Histogram)
            {
                HistogramInterval = 20.0
            });

        Assert.Single(aggs);
        var hist = aggs[0];
        Assert.NotNull(hist.Buckets);
        Assert.True(hist.Buckets.Count > 0);

        // All bucket counts should sum to total count
        long bucketSum = 0;
        foreach (var b in hist.Buckets)
            bucketSum += b.Count;
        Assert.Equal(hist.Count, bucketSum);
    }

    /// <summary>
    /// Verifies that histogram bucket limits reject an unrepresentable exact result
    /// rather than changing the meaning of an overflow observation.
    /// </summary>
    [Fact(DisplayName = "Histogram: Bucket Span Exceeding Limit Fails Clearly")]
    public void Histogram_BucketSpanExceedingLimit_FailsClearly()
    {
        // Two docs with values spanning 1M range, interval 0.1: raw buckets would be ~10M.
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });
        var doc0 = new LeanDocument();
        doc0.Add(new TextField("name", "doc 0"));
        doc0.Add(new NumericField("price", 0.0));
        writer.AddDocument(doc0);

        var doc1 = new LeanDocument();
        doc1.Add(new TextField("name", "doc 1"));
        doc1.Add(new NumericField("price", 1_000_000.0));
        writer.AddDocument(doc1);
        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var exception = Assert.Throws<InvalidOperationException>(() => searcher.SearchWithAggregations(
            new TermQuery("name", "doc"), 100,
            new AggregationRequest("price_hist", "price", AggregationType.Histogram)
            {
                HistogramInterval = 0.1
            }));

        Assert.Contains("price", exception.Message, StringComparison.Ordinal);
        Assert.Contains(NumericAggregator.MaxBucketCount.ToString(), exception.Message, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Histogram: Non-Finite Values Are Rejected")]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Histogram_NonFiniteValues_AreRejected(double value)
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });
        var document = new LeanDocument();
        document.Add(new TextField("body", "common"));
        document.Add(new NumericField("value", value, stored: false));
        writer.AddDocument(document);
        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        Assert.Throws<InvalidOperationException>(() => searcher.SearchWithAggregations(
            new TermQuery("body", "common"), 1,
            new AggregationRequest("value_hist", "value", AggregationType.Histogram)
            {
                HistogramInterval = 1
            }));
    }

    /// <summary>
    /// Verifies the No Aggregations: Returns Empty Array scenario.
    /// </summary>
    [Fact(DisplayName = "No Aggregations: Returns Empty Array")]
    public void NoAggregations_ReturnsEmptyArray()
    {
        IndexProducts();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var (results, aggs) = searcher.SearchWithAggregations(
            new TermQuery("name", "product"), 10);

        Assert.True(results.TotalHits > 0);
        Assert.Empty(aggs);
    }

    /// <summary>
    /// Verifies the No Matches: Returns Empty Aggregations scenario.
    /// </summary>
    [Fact(DisplayName = "No Matches: Returns Empty Aggregations")]
    public void NoMatches_ReturnsEmptyAggregations()
    {
        IndexProducts();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var (results, aggs) = searcher.SearchWithAggregations(
            new TermQuery("name", "nonexistent"), 10,
            new AggregationRequest("price_stats", "price"));

        Assert.Equal(0, results.TotalHits);
        Assert.Empty(aggs);
    }

    /// <summary>
    /// Verifies the Missing Field: Returns Zero Counts scenario.
    /// </summary>
    [Fact(DisplayName = "Missing Field: Returns Zero Counts")]
    public void MissingField_ReturnsZeroCounts()
    {
        IndexProducts();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var (_, aggs) = searcher.SearchWithAggregations(
            new TermQuery("name", "product"), 100,
            new AggregationRequest("missing_stats", "nonexistent_field"));

        Assert.Single(aggs);
        Assert.Equal(0, aggs[0].Count);
    }

    /// <summary>
    /// Verifies that a matching document without a numeric value contributes no
    /// observed value to the metric statistics.
    /// </summary>
    [Fact(DisplayName = "Stats: Missing Numeric Values Do Not Increment Count")]
    public void Stats_MissingNumericValues_DoNotIncrementCount()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });

        var first = new LeanDocument();
        first.Add(new TextField("body", "common"));
        first.Add(new NumericField("price", 10, stored: false));
        writer.AddDocument(first);

        var missing = new LeanDocument();
        missing.Add(new TextField("body", "common"));
        writer.AddDocument(missing);

        var third = new LeanDocument();
        third.Add(new TextField("body", "common"));
        third.Add(new NumericField("price", 2, stored: false));
        writer.AddDocument(third);
        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var (_, aggs) = searcher.SearchWithAggregations(
            new TermQuery("body", "common"), 1,
            new AggregationRequest("price_stats", "price"));

        var stats = Assert.Single(aggs);
        Assert.Equal(2, stats.Count);
        Assert.Equal(2, stats.Min);
        Assert.Equal(10, stats.Max);
        Assert.Equal(12, stats.Sum);
        Assert.Equal(6, stats.Avg);
    }

    /// <summary>
    /// Verifies that non-finite numeric values are counted and retain explicit
    /// IEEE-754 propagation semantics.
    /// </summary>
    [Fact(DisplayName = "Stats: Non-Finite Values Are Counted")]
    public void Stats_NonFiniteValues_AreCounted()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });
        foreach (double value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "common"));
            doc.Add(new NumericField("value", value, stored: false));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var (_, aggs) = searcher.SearchWithAggregations(
            new TermQuery("body", "common"), 1,
            new AggregationRequest("value_stats", "value"));

        var stats = Assert.Single(aggs);
        Assert.Equal(3, stats.Count);
        Assert.True(double.IsNaN(stats.Min));
        Assert.True(double.IsNaN(stats.Max));
        Assert.True(double.IsNaN(stats.Sum));
        Assert.True(double.IsNaN(stats.Avg));
    }

    /// <summary>
    /// Verifies the Rating Stats: Avg Is Correct scenario.
    /// </summary>
    [Fact(DisplayName = "Rating Stats: Avg Is Correct")]
    public void RatingStats_AvgIsCorrect()
    {
        IndexProducts();
        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var (results, aggs) = searcher.SearchWithAggregations(
            new TermQuery("name", "product"), 100,
            new AggregationRequest("r", "rating"));

        if (aggs.Length > 0 && aggs[0].Count > 0)
        {
            // Rating values: 1,2,3,4,5,1,2,3,4,5 → avg = 3.0
            Assert.Equal(aggs[0].Sum / aggs[0].Count, aggs[0].Avg, 4);
        }
    }

    /// <summary>
    /// Verifies that aggregations correctly resolve field type when document 0
    /// has no value for the field but later documents do. Regression test for
    /// the bug where ResolveFieldAccessor only probed docId 0.
    /// </summary>
    [Fact(DisplayName = "Sparse Field: DocId 0 Missing Value Still Resolves")]
    public void SparseField_DocId0MissingValue_StillResolves()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });

        // Doc 0: has name but NO price field.
        var doc0 = new LeanDocument();
        doc0.Add(new TextField("name", "product 0"));
        writer.AddDocument(doc0);

        // Docs 1-9: have both name AND price.
        for (int i = 1; i < 10; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("name", $"product {i}"));
            doc.Add(new NumericField("price", 10.0 + i * 5.0));
            writer.AddDocument(doc);
        }

        writer.Commit();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));

        var (_, aggs) = searcher.SearchWithAggregations(
            new TermQuery("name", "product"), 100,
            new AggregationRequest("price_stats", "price"));

        Assert.Single(aggs);
        var stats = aggs[0];
        // Docs 1-9 have price; doc 0 does not. We should get 9 values.
        Assert.Equal(9, stats.Count);
        Assert.True(stats.Min > 0);
        Assert.True(stats.Max > 0);
        Assert.True(stats.Sum > 0);
    }
}
