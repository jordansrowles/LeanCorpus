using Rowles.LeanCorpus.Search.Aggregations;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Unit coverage for reusable numeric aggregation states.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class NumericAggregationExecutionTests
{
    [Fact(DisplayName = "Numeric aggregation states: Stats Preserve Exact Semantics")]
    public void StatsState_PreservesExactSemantics()
    {
        var state = Assert.IsType<StatsAggregationState>(
            NumericAggregationStateFactory.Create(new AggregationRequest("stats", "value")));

        state.Collect(NumericDocumentValues.Single(2L));
        state.Collect(NumericDocumentValues.Multiple(new long[] { 4, 6 }));

        var result = state.Finish();
        Assert.Equal(3, result.Count);
        Assert.Equal(2, result.Min);
        Assert.Equal(6, result.Max);
        Assert.Equal(12, result.Sum);
        Assert.Equal(4, result.Avg);
    }

    [Fact(DisplayName = "Numeric aggregation states: Histogram Preserves Buckets")]
    public void HistogramState_PreservesBuckets()
    {
        var state = Assert.IsType<HistogramAggregationState>(
            NumericAggregationStateFactory.Create(new AggregationRequest("histogram", "value", AggregationType.Histogram)
            {
                HistogramInterval = 10
            }));

        state.Collect(NumericDocumentValues.Multiple(new double[] { 1, 11, 19 }));

        var result = state.Finish();
        Assert.Equal(3, result.Count);
        Assert.Equal([new HistogramBucket(0, 10, 1), new HistogramBucket(10, 20, 2)], result.Buckets!);
    }

    [Fact(DisplayName = "Numeric aggregation states: Merge Rejects Incompatible Configuration")]
    public void Merge_RejectsIncompatibleConfiguration()
    {
        var request = new AggregationRequest("one", "price", AggregationType.Histogram);
        AggregationRequest[] others =
        [
            new("one", "rating", AggregationType.Histogram), new("one", "price"),
            new("one", "price", AggregationType.Histogram) { HistogramInterval = request.HistogramInterval + 1 },
            new("one", "price", AggregationType.Histogram) { CardinalityPrecision = request.CardinalityPrecision + 1 },
            new("one", "price", AggregationType.Histogram) { TDigestCompression = request.TDigestCompression + 1 },
            new("one", "price", AggregationType.Histogram) { HdrHighestTrackableValue = request.HdrHighestTrackableValue + 1 },
            new("one", "price", AggregationType.Histogram) { HdrSignificantDigits = request.HdrSignificantDigits == 3 ? 2 : 3 },
            new("one", "price", AggregationType.Histogram) { Percentiles = [12] },
        ];
        foreach (var other in others)
            Assert.Throws<ArgumentException>(() => AggregationMergeCompatibility.EnsureCompatible(request, other));
        AggregationMergeCompatibility.EnsureCompatible(request, new("another", "price", AggregationType.Histogram));

        var left = new StatsAggregationState(new AggregationRequest("one", "price"));
        left.Collect(NumericDocumentValues.Multiple(new double[] { 1, 2 }));
        Assert.Throws<ArgumentException>(() => left.MergeFrom(new StatsAggregationState(new AggregationRequest("one", "rating"))));
        Assert.Equal(2, left.Finish().Count);
    }

    [Fact(DisplayName = "Numeric aggregation states: Cardinality And Percentiles Consume Numeric Values")]
    public void ApproximateStates_ConsumeNumericValues()
    {
        var cardinality = Assert.IsType<CardinalityAggregationState>(
            NumericAggregationStateFactory.Create(new AggregationRequest("cardinality", "value", AggregationType.Cardinality)));
        var digest = Assert.IsType<TDigestPercentilesAggregationState>(
            NumericAggregationStateFactory.Create(new AggregationRequest("digest", "value", AggregationType.TDigestPercentiles) { Percentiles = [50, 99] }));
        var hdr = Assert.IsType<HdrPercentilesAggregationState>(
            NumericAggregationStateFactory.Create(new AggregationRequest("hdr", "latency", AggregationType.HdrPercentiles) { HdrHighestTrackableValue = 10_000, Percentiles = [50, 99] }));

        cardinality.Collect(NumericDocumentValues.Multiple(new long[] { 1, 1, 2, 3 }));
        digest.Collect(NumericDocumentValues.Multiple(new double[] { 1, 2, 3, 4, 5 }));
        hdr.Collect(NumericDocumentValues.Multiple(new long[] { 1, 10, 100, 1_000 }));

        Assert.InRange(((CardinalityAggregationResult)cardinality.Finish()).EstimatedCardinality, 2.5, 3.5);
        var digested = (PercentileAggregationResult)digest.Finish();
        Assert.Equal([50d, 99d], digested.Percentiles.Select(value => value.Percentile));
        Assert.Equal(5, digested.Count);
        Assert.InRange(digested.Percentiles[0].Value, 2.5, 3.5);
        Assert.InRange(digested.Percentiles[1].Value, 4.5, 5);
        var recorded = (PercentileAggregationResult)hdr.Finish();
        Assert.Equal(4, recorded.Count);
        Assert.All(recorded.Percentiles, static value => Assert.InRange(value.Value, value.Percentile <= 50 ? 9.9 : 990, value.Percentile <= 50 ? 10.1 : 1010));
    }
}
