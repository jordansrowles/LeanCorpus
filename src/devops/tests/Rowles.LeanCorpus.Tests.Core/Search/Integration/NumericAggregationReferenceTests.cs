using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Compares every numeric aggregation with the same figures worked out from the documents.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class NumericAggregationReferenceTests : IClassFixture<NumericAggregationReferenceTests.Shelf>
{
    private static readonly double[] s_percentiles = [0, 1, 7, 14, 25, 28, 50, 55, 56, 75, 90, 99, 99.9, 100];

    private readonly Shelf _shelf;

    public NumericAggregationReferenceTests(Shelf shelf) => _shelf = shelf;

    #region Whole searches

    public static TheoryData<string, string> Selections
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (string group in new[] { "all", "half", "few", "one", "blank" })
                foreach (string name in new[] { "price", "stock" })
                    data.Add(group, name);
            return data;
        }
    }

    [Theory(DisplayName = "Numeric aggregations: Every figure matches working it out from the documents")]
    [MemberData(nameof(Selections))]
    public void EveryFigure_MatchesTheDocuments(string group, string field)
    {
        double[] values = _shelf.Values(group, field);
        AggregationRequest[] requests =
        [
            new("stats", field),
            new("histogram", field, AggregationType.Histogram) { HistogramInterval = 0.1 },
            new("wide", field, AggregationType.Histogram) { HistogramInterval = 7.3 },
            new("distinct", field, AggregationType.Cardinality),
            new("digest", field, AggregationType.TDigestPercentiles) { Percentiles = s_percentiles },
            .. field == "stock" ? new[] { new AggregationRequest("hdr", field, AggregationType.HdrPercentiles) { Percentiles = s_percentiles, HdrHighestTrackableValue = 1_000 } } : [],
        ];

        foreach (var results in Routes(new TermQuery("group", group), requests))
        {
            Assert.Equal(requests.Select(request => (request.Name, request.Field)), results.Select(result => (result.Name, result.Field)));
            foreach (var result in results)
            {
                Assert.Equal(values.Length, result.Count);
                Assert.Equal(values.DefaultIfEmpty().Min(), result.Min);
                Assert.Equal(values.DefaultIfEmpty().Max(), result.Max);
                Assert.Equal(values.Sum(), result.Sum, 1e-6);
                Assert.Equal(values.DefaultIfEmpty().Average(), result.Avg, 1e-6);
            }

            CheckBuckets(results[1], values, 0.1);
            CheckBuckets(results[2], values, 7.3);
            CheckDistinct(results[3], values);
            CheckPercentiles(results[4], values, rankError: 0.02, relativeError: 0);
            if (field == "stock")
                CheckPercentiles(results[5], values, rankError: 0, relativeError: 0.001);
        }
    }

    [Fact(DisplayName = "Numeric aggregations: A search without matches gives no figures, and one without values gives zeros")]
    public void NothingToCount_GivesNoFigures()
    {
        AggregationRequest[] requests = [new("stats", "price"), new("distinct", "price", AggregationType.Cardinality), new("digest", "price", AggregationType.TDigestPercentiles)];
        Assert.Empty(_shelf.Searcher.SearchWithAggregations(new TermQuery("group", "nobody"), 1, requests).Aggregations);

        var blank = _shelf.Searcher.SearchWithAggregations(new TermQuery("group", "blank"), 1, requests).Aggregations;
        Assert.All(blank, result => Assert.Equal((0L, 0d, 0d, 0d, 0d), (result.Count, result.Min, result.Max, result.Sum, result.Avg)));
        Assert.Equal(0, Assert.IsType<CardinalityAggregationResult>(blank[1]).EstimatedCardinality);
    }

    private IEnumerable<IReadOnlyList<AggregationResult>> Routes(Query query, AggregationRequest[] requests)
    {
        var token = TestContext.Current.CancellationToken;
        yield return _shelf.Searcher.SearchWithAggregations(query, 1, requests).Aggregations;
        yield return _shelf.Searcher.SearchWithAggregations(query, 0, requests, token).Aggregations;
        yield return [.. _shelf.Searcher.SearchWithAggregations(query, 1, (IReadOnlyList<ISearchAggregationRequest>)requests, token).Aggregations.Cast<AggregationResult>()];
    }

    #endregion

    #region Checks

    private static void CheckBuckets(AggregationResult result, double[] values, double interval)
    {
        if (values.Length == 0)
        {
            Assert.Null(result.Buckets);
            return;
        }

        var buckets = result.Buckets!;
        Assert.Equal(values.Length, buckets.Sum(bucket => bucket.Count));
        Assert.True(buckets[0].Count > 0 && buckets[^1].Count > 0);
        for (int i = 0; i < buckets.Count; i++)
        {
            var bucket = buckets[i];
            Assert.Equal(interval, bucket.UpperBound - bucket.LowerBound, 1e-9);
            if (i > 0)
                Assert.True(buckets[i - 1].UpperBound.Equals(bucket.LowerBound), $"bucket {i} starts at {bucket.LowerBound:R}, the one before ends at {buckets[i - 1].UpperBound:R}"); // NOSONAR: S1244, buckets must meet exactly.
            Assert.True(bucket.Count == values.Count(value => value >= bucket.LowerBound && value < bucket.UpperBound), $"{bucket}");
        }
    }

    private static void CheckDistinct(AggregationResult result, double[] values)
    {
        var distinct = Assert.IsType<CardinalityAggregationResult>(result);
        int expected = values.Distinct().Count();
        Assert.InRange(distinct.EstimatedCardinality, expected * (1 - 4 * distinct.ExpectedRelativeError), expected * (1 + 4 * distinct.ExpectedRelativeError));
    }

    /// <summary>An exact percentile is the smallest value that has at least that share of the values at or below it.</summary>
    private static void CheckPercentiles(AggregationResult result, double[] values, double rankError, double relativeError)
    {
        var percentiles = Assert.IsType<PercentileAggregationResult>(result).Percentiles;
        Assert.Equal(s_percentiles, percentiles.Select(item => item.Percentile));
        if (values.Length == 0)
        {
            Assert.All(percentiles, item => Assert.Equal(0, item.Value));
            return;
        }

        double[] sorted = [.. values.Order()];
        foreach (var (percentile, value) in percentiles)
        {
            // A digest may also answer between two neighbouring values.
            decimal rank = decimal.Parse(percentile.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) * sorted.Length / 100m, slack = (decimal)rankError * sorted.Length + (rankError > 0 ? 1 : 0);
            double low = At(rank - slack), high = At(rank + slack);
            Assert.True(value >= low - Math.Abs(low) * relativeError && value <= high + Math.Abs(high) * relativeError, $"{result.Name} {percentile}%: {value:R} is not between {low:R} and {high:R}");
            Assert.InRange(value, sorted[0], sorted[^1]);
        }

        double At(decimal rank) => sorted[(int)Math.Clamp(Math.Ceiling(rank) - 1, 0, sorted.Length - 1)];
    }

    #endregion

    #region Parts

    [Fact(DisplayName = "Histogram aggregation: Random values fall in the bucket that names them")]
    public void Histogram_ValuesFallInTheBucketThatNamesThem()
    {
        var random = new Random(20261224); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 400; round++)
        {
            double interval = new[] { 0.1, 0.3, 0.7, 1 / 3d, 1e-3, 1.1, 10, 1e9 }[random.Next(8)];
            // Values on a bound, and the closest numbers on both sides of it, are the ones that rounding can misplace.
            double[] values = [.. Enumerable.Range(0, 30).Select(_ => random.Next(-300, 300) * interval).SelectMany(value => new[] { value, Math.BitIncrement(value), Math.BitDecrement(value) })];
            var state = new HistogramAggregationState(new AggregationRequest("h", "f", AggregationType.Histogram) { HistogramInterval = interval });
            foreach (double value in values)
                state.Collect(NumericDocumentValues.Single(value));

            var buckets = state.Finish().Buckets!;
            for (int i = 0; i < buckets.Count; i++)
                Assert.True(buckets[i].Count == values.Count(value => value >= buckets[i].LowerBound && value < buckets[i].UpperBound), $"interval {interval:R}, {buckets[i]}");
        }
    }

    [Theory(DisplayName = "Histogram aggregation: Values too far apart are refused with a clear message")]
    [InlineData(-9.2e18, 9.2e18)]
    [InlineData(0, 9223372036854775808d)]
    [InlineData(0, -9.3e18)]
    [InlineData(0, 100_000)]
    [InlineData(double.MinValue, double.MaxValue)]
    [InlineData(18014398509481984d, 18014398509481984d)] // Two to the power of 54, where the next whole number has no value of its own.
    public void Histogram_TooWide_IsRefused(double first, double second)
    {
        var state = new HistogramAggregationState(new AggregationRequest("h", "f", AggregationType.Histogram) { HistogramInterval = 1 });
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            state.Collect(NumericDocumentValues.Single(first));
            state.Collect(NumericDocumentValues.Single(second));
        });
        Assert.Contains("'f'", error.Message, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "HDR percentiles: Every whole percentile of 1 to n is the exact rank")]
    [InlineData(100)]
    [InlineData(1_000)]
    [InlineData(200)]
    [InlineData(7)]
    public void Hdr_WholePercentiles_AreExact(int count)
    {
        var histogram = new HdrHistogram(10_000, 5);
        for (int value = 1; value <= count; value++)
            histogram.RecordValue(value);

        for (int percentile = 0; percentile <= 100; percentile++)
            Assert.Equal(Math.Max(1, (percentile * count + 99) / 100), histogram.ValueAtPercentile(percentile));
        Assert.Equal(Math.Max(1, (999 * count + 999) / 1_000), histogram.ValueAtPercentile(99.9));
    }

    [Theory(DisplayName = "HDR percentiles: The rank is exact when the share of the count is a whole number")]
    [InlineData(4.03, 1_000_000, 40_300)]
    [InlineData(4.03, 1_000_001, 40_301)]
    [InlineData(42.86, 1_000_000_007, 428_600_004)]
    [InlineData(99.9, 1_000, 999)]
    public void Hdr_Rank_IsExact(double percentile, long count, long rank)
    {
        // The value 1 fills every place before the rank, and the value 2 the rest.
        var histogram = new HdrHistogram(10);
        histogram.RecordValue(1, rank - 1);
        histogram.RecordValue(2);
        histogram.RecordValue(3, count - rank);
        Assert.Equal(2, histogram.ValueAtPercentile(percentile));
    }

    [Fact(DisplayName = "Numeric aggregations: Partial results merged together equal the whole")]
    public void Merged_EqualsTheWhole()
    {
        var random = new Random(3); // NOSONAR: S2245, repeatable test data, not security.
        long[] values = [.. Enumerable.Range(0, 60).Select(_ => (long)random.Next(500))];
        AggregationRequest[] requests =
            [.. Enum.GetValues<AggregationType>().Select(type => new AggregationRequest("a", "f", type) { Percentiles = [0, 10, 50, 90, 100], HdrHighestTrackableValue = 500 })];
        for (int i = 0; i < requests.Length; i++)
        {
            foreach (int cut in new[] { 0, 1, 25, 60 })
            {
                var merged = Collect(requests[i], values[..cut]);
                merged.MergeFrom(Collect(requests[i], values[cut..]));
                Assert.Equivalent(Collect(requests[i], values).Finish(), merged.Finish(), strict: true);
            }

            foreach (var other in requests.Where((_, other) => other != i))
                Assert.Throws<ArgumentException>(() => Collect(requests[i], values).MergeFrom(Collect(other, values)));
        }

        static INumericAggregationState Collect(AggregationRequest request, long[] values)
        {
            var state = NumericAggregationStateFactory.Create(request);
            foreach (long value in values)
                state.Collect(NumericDocumentValues.Single(value));
            return state;
        }
    }

    [Theory(DisplayName = "HDR percentiles: Every value stays within the promised digits and never below the lowest one")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Hdr_KeepsItsDigits(int digits)
    {
        var random = new Random(digits); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 2_000; round++)
        {
            long value = random.NextInt64(long.MaxValue) >> random.Next(63);
            var histogram = new HdrHistogram(long.MaxValue, digits);
            histogram.RecordValue(value, 3);
            Assert.Equal((3L, value, value), (histogram.TotalCount, histogram.Min, histogram.Max));
            long answer = histogram.ValueAtPercentile(random.Next(101));
            Assert.Equal(value, answer); // A single value is both the lowest and the highest.

            histogram.RecordValue(0);
            answer = histogram.ValueAtPercentile(100);
            Assert.InRange(answer, value - value / Math.Pow(10, digits), value);
        }
    }

    #endregion

    public sealed class Shelf : IDisposable
    {
        private readonly TestDirectoryFixture _fixture = new();
        private readonly MMapDirectory _directory;
        private readonly List<(string[] Groups, double[] Prices, long[] Stock)> _books = [];

        public Shelf()
        {
            var random = new Random(11); // NOSONAR: S2245, repeatable test data, not security.
            _directory = new MMapDirectory(_fixture.Path);
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance }))
            {
                for (int i = 0; i < 900; i++)
                {
                    string[] groups = i % 50 == 49 ? ["blank"] : ["all", .. i % 2 == 0 ? new[] { "half" } : [], .. i % 90 == 3 ? new[] { "few" } : [], .. i == 500 ? new[] { "one" } : []];
                    int prices = i == 500 ? 1 : random.Next(-1, 4), stocks = i == 500 ? 1 : random.Next(-1, 4);
                    bool blank = groups[0] == "blank", deleted = i % 13 == 5 && i != 500;
                    double[] price = blank ? [] : [.. Enumerable.Range(0, Math.Max(prices, 0)).Select(_ => random.Next(-200, 800) / 10d)];
                    long[] stock = blank ? [] : [.. Enumerable.Range(0, Math.Max(stocks, 0)).Select(_ => (long)random.Next(1_000))];
                    var document = new LeanDocument();
                    document.Add(new StringField("id", $"{i}"));
                    foreach (string group in groups)
                        document.Add(new StringField("group", group));
                    foreach (double value in price)
                        document.Add(new NumericField("price", value));
                    foreach (long value in stock)
                        document.Add(new Int64Field("stock", value));
                    writer.AddDocument(document);
                    if (!deleted)
                        _books.Add((groups, price, stock));
                    if (i % 300 == 299)
                        writer.Commit();
                }

                for (int i = 5; i < 900; i += 13)
                    if (i != 500)
                        writer.DeleteDocuments(new TermQuery("id", $"{i}"));
                writer.Commit();
            }

            Searcher = new IndexSearcher(_directory);
        }

        internal IndexSearcher Searcher { get; }

        internal double[] Values(string group, string field) =>
            [.. _books.Where(book => book.Groups.Contains(group)).SelectMany(book => field == "price" ? book.Prices : book.Stock.Select(value => (double)value))];

        public void Dispose()
        {
            Searcher.Dispose();
            _directory.Dispose();
            _fixture.Dispose();
        }
    }
}
