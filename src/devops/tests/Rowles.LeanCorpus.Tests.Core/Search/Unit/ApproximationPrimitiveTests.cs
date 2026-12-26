using System.Buffers.Binary;
using System.Numerics;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum.Providers;
using Rowles.LeanCorpus.Search.Aggregations;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Deterministic coverage for cardinality and percentile primitives.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class ApproximationPrimitiveTests
{
    [Fact(DisplayName = "HLL++: Sparse Dense Merge And Deterministic Accuracy")]
    public void HyperLogLogPlusPlus_CoversCoreContracts()
    {
        var sparse = new HyperLogLogPlusPlus(10);
        Assert.Equal(0, sparse.Estimate());
        for (int i = 0; i < 10; i++) sparse.Add(42L);
        Assert.InRange(sparse.Estimate(), 0.9, 1.1);

        var left = new HyperLogLogPlusPlus(14);
        var right = new HyperLogLogPlusPlus(14);
        for (int i = 0; i < 50_000; i++) (i < 25_000 ? left : right).Add((long)i);
        Assert.False(left.IsSparse);
        left.MergeFrom(right);
        left.MergeFrom(right);
        for (int i = 0; i < 50_000; i++) left.Add((long)i);
        Assert.InRange(Math.Abs(left.Estimate() - 50_000d) / 50_000d, 0, left.ExpectedRelativeError * 4);
        Assert.Throws<ArgumentException>(() => left.MergeFrom(new HyperLogLogPlusPlus(13)));
    }

    [Theory(DisplayName = "HLL++: Deterministic Accuracy Across Cardinalities")]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1_000)]
    [InlineData(10_000)]
    [InlineData(100_000)]
    public void HyperLogLogPlusPlus_EstimatesKnownCardinalities(int cardinality)
    {
        var sketch = new HyperLogLogPlusPlus();
        for (int i = 0; i < 3 * cardinality; i++) sketch.Add((long)(i % cardinality));

        Assert.InRange(Math.Abs(sketch.Estimate() - cardinality) / cardinality, 0, sketch.ExpectedRelativeError * 4);
    }

    [Fact(DisplayName = "HLL++: Precision Thresholds Match Reference Data")]
    public void HyperLogLogPlusPlus_ThresholdsMatchPublishedValues()
    {
        double[] expected = [10, 20, 40, 80, 220, 400, 900, 1_800, 3_100, 6_500, 11_500, 20_000, 50_000, 120_000, 350_000];
        for (int precision = 4; precision <= 18; precision++)
            Assert.Equal(expected[precision - 4], HyperLogLogPlusPlusData.Threshold(precision));

        Assert.Equal(17.1612, HyperLogLogPlusPlusData.EstimateBias(5, 27.5), precision: 4);
        Assert.Throws<ArgumentOutOfRangeException>(() => new HyperLogLogPlusPlus(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HyperLogLogPlusPlus(19));
        Assert.Equal(4, new HyperLogLogPlusPlus(4).Precision);
        Assert.Equal(18, new HyperLogLogPlusPlus(18).Precision);
    }

    [Fact(DisplayName = "HLL++: Every Published Estimate Less Its Bias Is A Whole Cardinality")]
    public void HyperLogLogPlusPlus_EveryEstimateLessItsBiasIsAWholeCardinality()
    {
        for (int precision = 4; precision <= 18; precision++)
        {
            ReadOnlySpan<double> estimates = HyperLogLogPlusPlusData.RawEstimates(precision);
            ReadOnlySpan<double> biases = HyperLogLogPlusPlusData.Biases(precision);
            Assert.Equal(estimates.Length, biases.Length);
            Assert.InRange(estimates.Length, 79, 201);
            // The authors measured evenly spaced cardinalities up to five times the registers, so one wrong number shows.
            double step = Math.Max(1, 5d * (1 << precision) / 200);
            double previous = 0;
            for (int i = 0; i < estimates.Length; i++)
            {
                double cardinality = estimates[i] - biases[i];
                string where = $"precision {precision}, entry {i}: {estimates[i]} less {biases[i]}";
                Assert.True(Math.Abs(cardinality - Math.Round(cardinality)) < 1e-6, where);
                // The spacing is rounded, and the first cardinality of the larger tables is 1.
                if (i > 0)
                    Assert.True(Math.Abs(cardinality - previous - step) < 1.01, where);
                else
                    Assert.Equal(1, Math.Round(cardinality));
                previous = cardinality;
            }
        }
    }

    [Fact(DisplayName = "HLL++: Known Registers Give The Published Formula")]
    public void HyperLogLogPlusPlus_KnownRegistersGiveThePublishedFormula()
    {
        for (int precision = 4; precision <= 18; precision++)
        {
            double registers = 1 << precision;
            double alpha = precision switch { 4 => 0.673, 5 => 0.697, 6 => 0.709, _ => 0.7213 / (1 + (1.079 / registers)) };

            // Above five times the registers the estimate is not corrected.
            Assert.Equal(1, WithRanks(precision, 10, 10).Estimate() / (alpha * registers * 1024), 1e-9);

            // Below it, the bias is taken off.
            double raw = alpha * registers / ((0.25 + 0.125) / 2);
            Assert.InRange(raw / registers, 3.5, 4.5);
            Assert.Equal(1, WithRanks(precision, 2, 3).Estimate() / (raw - HyperLogLogPlusPlusData.EstimateBias(precision, raw)), 1e-9);
        }
    }

    /// <summary>A sketch whose even registers hold one rank and whose odd registers hold another.</summary>
    private static HyperLogLogPlusPlus WithRanks(int precision, int even, int odd)
    {
        var sketch = new HyperLogLogPlusPlus(precision);
        for (ulong register = 0; register < 1UL << precision; register++)
            sketch.AddHash((register << (64 - precision)) | (1UL << (64 - precision - (register % 2 == 0 ? even : odd))));
        _ = sketch.GetRegisterForTesting(0);
        return sketch;
    }

    [Theory(DisplayName = "HLL++: Average Estimates Have No Bias")]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(9)]
    public void HyperLogLogPlusPlus_AverageEstimatesHaveNoBias(int precision)
    {
        const int trials = 400;
        int registers = 1 << precision;
        // Counts below, inside and above the range the bias tables correct.
        foreach (double load in new[] { 1.5, 2.5, 4, 8 })
        {
            int cardinality = (int)(registers * load);
            double sum = 0;
            for (ulong trial = 0; trial < trials; trial++)
            {
                var sketch = new HyperLogLogPlusPlus(precision);
                for (ulong i = 0; i < (ulong)cardinality; i++)
                    sketch.AddHash(Mix((trial * 1_000_003) + i));
                _ = sketch.GetRegisterForTesting(0);
                sum += sketch.Estimate();
            }
            double error = (sum / trials / cardinality) - 1;
            double allowed = 4 * new HyperLogLogPlusPlus(precision).ExpectedRelativeError / Math.Sqrt(trials);
            Assert.True(Math.Abs(error) < allowed + 0.01, $"{cardinality} values: average error {error:P2}, allowed {allowed + 0.01:P2}");
        }
    }

    [Fact(DisplayName = "HLL++: Sparse Encoding Uses Corrected Dense Index And Rank")]
    public void HyperLogLogPlusPlus_SparseEncodingReconstructsDenseRegisters()
    {
        const int precision = 14;
        const int index = 7_321;
        const int rank = 9;
        ulong hash = ((ulong)index << (64 - precision)) | (1UL << (64 - precision - rank));
        uint encoded = HyperLogLogPlusPlus.EncodeSparseHash(hash);

        Assert.Equal(index, HyperLogLogPlusPlus.DecodeDenseIndex(encoded, precision));
        Assert.Equal(rank, HyperLogLogPlusPlus.DecodeDenseRank(encoded, precision));
    }

    [Fact(DisplayName = "HLL++: Sparse Storage Deduplicates Compresses And Converts Without Register Loss")]
    public void HyperLogLogPlusPlus_SparseStorageAndDenseTransitionPreserveState()
    {
        // While it is sparse, a value is stored once, and in less room than its four bytes.
        var small = new HyperLogLogPlusPlus();
        for (ulong i = 0; i < 900; i++)
            small.AddHash(Mix(i % 300));
        Assert.True(small.IsSparse);
        Assert.Equal(300, small.SparseCountForTesting);
        Assert.InRange(small.SparsePayloadBytesForTesting, 300, 300 * sizeof(uint) - 1);

        var sketch = new HyperLogLogPlusPlus(4);
        var expected = new byte[sketch.RegisterCount];
        for (ulong i = 0; i < 200; i++)
        {
            ulong hash = Mix(i);
            sketch.AddHash(hash);
            sketch.AddHash(hash);
            int index = (int)(hash >> 60);
            byte rank = (byte)Math.Min(61, BitOperations.LeadingZeroCount(hash << 4) + 1);
            expected[index] = Math.Max(expected[index], rank);
        }

        Assert.False(sketch.IsSparse);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], sketch.GetRegisterForTesting(i));
    }

    [Fact(DisplayName = "HLL++: Numeric Hash Input Is Explicitly Little Endian")]
    public void HyperLogLogPlusPlus_NumericHashInputIsLittleEndian()
    {
        const long value = 0x0102030405060708;
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        uint expected = HyperLogLogPlusPlus.EncodeSparseHash(XxHash64.Compute(bytes));
        var sketch = new HyperLogLogPlusPlus();
        sketch.Add(value);
        Assert.True(sketch.ContainsSparseValueForTesting(expected));
    }

    [Fact(DisplayName = "HLL++: All Sparse And Dense Merge Combinations Match Union")]
    public void HyperLogLogPlusPlus_AllMergeCombinationsMatchUnion()
    {
        AssertMergeEquivalent(14, 100, 100);
        AssertMergeEquivalent(10, 100, 20_000);
        AssertMergeEquivalent(10, 20_000, 100);
        AssertMergeEquivalent(10, 20_000, 20_000);
    }

    [Fact(DisplayName = "HLL++: Bounded Statistical Error Across Precisions")]
    public void HyperLogLogPlusPlus_StatisticalErrorRemainsBounded()
    {
        foreach (int precision in new[] { 8, 12, 16 })
        {
            double squaredError = 0;
            const int cardinality = 50_000;
            const int trials = 5;
            for (int trial = 0; trial < trials; trial++)
            {
                var sketch = new HyperLogLogPlusPlus(precision);
                for (ulong i = 0; i < cardinality; i++)
                {
                    sketch.AddHash(Mix(i + (ulong)trial * cardinality));
                    sketch.AddHash(Mix(i / 2 + (ulong)trial * cardinality));
                }
                double relative = (sketch.Estimate() - cardinality) / cardinality;
                squaredError += relative * relative;
            }
            double rmse = Math.Sqrt(squaredError / trials);
            Assert.InRange(rmse, 0, new HyperLogLogPlusPlus(precision).ExpectedRelativeError * 3);
        }
    }

    [Theory(DisplayName = "HLL++: Merging small and large sketches gives the registers of the whole")]
    [InlineData(50_000, 500)]
    [InlineData(500, 50_000)]
    [InlineData(50_000, 50_000)]
    [InlineData(500, 500)]
    public void HyperLogLogPlusPlus_MergeKeepsEveryRegister(int leftCount, int rightCount)
    {
        var left = new HyperLogLogPlusPlus();
        var right = new HyperLogLogPlusPlus();
        var whole = new HyperLogLogPlusPlus();
        for (ulong i = 0; i < (ulong)leftCount; i++) { left.AddHash(Mix(i)); whole.AddHash(Mix(i)); }
        for (ulong i = 0; i < (ulong)rightCount; i++) { ulong hash = Mix(i + 1_000_000); right.AddHash(hash); whole.AddHash(hash); }
        Assert.Equal(leftCount == 500, left.IsSparse);
        Assert.Equal(rightCount == 500, right.IsSparse);

        left.MergeFrom(right);

        for (int i = 0; i < whole.RegisterCount; i++)
            Assert.Equal(whole.GetRegisterForTesting(i), left.GetRegisterForTesting(i));
    }

    private static void AssertMergeEquivalent(int precision, int leftCount, int rightCount)
    {
        var left = new HyperLogLogPlusPlus(precision);
        var right = new HyperLogLogPlusPlus(precision);
        var union = new HyperLogLogPlusPlus(precision);
        for (ulong i = 0; i < (ulong)leftCount; i++) { ulong hash = Mix(i); left.AddHash(hash); union.AddHash(hash); }
        for (ulong i = 0; i < (ulong)rightCount; i++) { ulong hash = Mix(i + (ulong)leftCount / 2); right.AddHash(hash); union.AddHash(hash); }
        left.MergeFrom(right);
        Assert.Equal(union.Estimate(), left.Estimate(), precision: 10);
    }

    private static ulong Mix(ulong value)
    {
        value += 0x9E3779B97F4A7C15UL;
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
        return value ^ (value >> 31);
    }

    [Fact(DisplayName = "t-digest: Quantiles And Merge Are Tail Aware")]
    public void TDigest_CoversCoreContracts()
    {
        var left = new TDigest(100); var right = new TDigest(100);
        for (int i = 1; i <= 10_000; i++) (i <= 5_000 ? left : right).Add(i);
        left.MergeFrom(right);
        Assert.InRange(left.Quantile(.5), 4_800, 5_200);
        foreach (double part in new[] { .9, .99, .999, .9999 })
            Assert.InRange(left.Quantile(part), 10_000 * part - 25, 10_000 * part + 25);
        Assert.Equal((1, 10_000), (left.Quantile(0), left.Quantile(1)));
        Assert.Equal(0, new TDigest().Quantile(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => left.Add(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => left.Quantile(1.1));
        Assert.Throws<ArgumentException>(() => left.MergeFrom(new TDigest(200)));
    }

    [Fact(DisplayName = "t-digest: Standard Percentiles Match A Deterministic Reference")]
    public void TDigest_StandardPercentilesRemainAccurate()
    {
        var digest = new TDigest(200);
        const int count = 10_000;
        for (int i = 1; i <= count; i++) digest.Add(i);

        foreach (double percentile in new[] { 0d, .5d, .9d, .95d, .99d, .999d, 1d })
        {
            double expected = Math.Max(1, Math.Ceiling(percentile * count));
            Assert.InRange(Math.Abs(digest.Quantile(percentile) - expected), 0, 75);
        }

        var identical = new TDigest();
        identical.Add(42); identical.Add(42); Assert.Equal(42, identical.Quantile(.5));
    }

    [Fact(DisplayName = "t-digest: The largest numbers do not overflow")]
    public void TDigest_LargestNumbers_DoNotOverflow()
    {
        var opposite = new TDigest();
        opposite.Add(-double.MaxValue);
        opposite.Add(double.MaxValue);
        Assert.Equal(0, opposite.Quantile(.5));

        var same = new TDigest(20);
        for (int i = 0; i < 10_000; i++)
            same.Add(double.MaxValue);
        foreach (double part in new[] { 0, .3, .5, 1 })
            Assert.InRange(same.Quantile(part), double.MaxValue * .999999, double.MaxValue);
    }

    [Fact(DisplayName = "HDR Histogram: Relative Buckets Percentiles And Merge")]
    public void HdrHistogram_CoversCoreContracts()
    {
        var left = new HdrHistogram(1_000_000, 3); var right = new HdrHistogram(1_000_000, 3);
        foreach (long value in new long[] { 1, 10, 100, 1_000 }) left.RecordValue(value);
        foreach (long value in new long[] { 10_000, 100_000 }) right.RecordValue(value);
        left.MergeFrom(right);
        Assert.Equal(6, left.TotalCount); Assert.Equal(1, left.Min); Assert.Equal(100_000, left.Max);
        long[] values = [1, 10, 100, 1_000, 10_000, 100_000];
        var distribution = left.EnumerateDistribution().OrderBy(static bucket => bucket.Value).ToArray();
        Assert.Equal(values.Length, distribution.Length);
        for (int i = 0; i < values.Length; i++)
        {
            Assert.Equal(1, distribution[i].Count);
            Assert.InRange(distribution[i].Value, values[i] * .999, values[i]);
            Assert.InRange(left.ValueAtPercentile(100d * (i + 1) / values.Length - 1), values[i] * .999, values[i]);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => left.RecordValue(1_000_001));
        Assert.Throws<ArgumentException>(() => left.MergeFrom(new HdrHistogram(10_000, 3)));
    }

    [Fact(DisplayName = "HDR Histogram: Latency Percentiles Stay Within Configured Precision")]
    public void HdrHistogram_HandlesBoundaryAndRepeatedValues()
    {
        var histogram = new HdrHistogram(1_000_000, 3);
        for (long i = 1; i <= 10_000; i++) histogram.RecordValue(i);
        histogram.RecordValue(1_000_000, 10);

        Assert.Equal(10_010, histogram.TotalCount);
        Assert.Equal(1, histogram.Min); Assert.Equal(1_000_000, histogram.Max);
        foreach (double percentile in new[] { 1, 50, 90, 95, 99, 99.9 })
        {
            // The value of this rank, less at most a thousandth.
            double exact = Math.Ceiling(percentile * 10_010 / 100);
            Assert.InRange(histogram.ValueAtPercentile(percentile), exact * .999, exact);
        }
        Assert.InRange(histogram.ValueAtPercentile(100), 999_000, 1_000_000);
    }

    [Fact(DisplayName = "t-digest: The median of a small group is exact")]
    public void TDigest_SmallGroup_MedianIsExact()
    {
        var known = new TDigest();
        foreach (double value in new double[] { 1000, 10, 100 }) known.Add(value);
        Assert.Equal(100, known.Quantile(.5));
        Assert.Equal((10, 1000), (known.Quantile(0), known.Quantile(1)));
        Assert.Equal(10, known.Quantile(.1));

        // Uneven gaps, so that a neighbour cannot stand in for the median.
        for (int count = 1; count < 2 * TDigest.DefaultCompression; count++)
        {
            double[] values = Enumerable.Range(1, count).Select(static i => (double)i * i * i).ToArray();
            var left = new TDigest();
            var right = new TDigest();
            for (int i = count - 1; i >= 0; i--)
                (i % 2 == 0 ? left : right).Add(values[i]);
            left.MergeFrom(right);

            double expected = (values[(count - 1) / 2] + values[count / 2]) / 2;
            Assert.Equal(expected, left.Quantile(.5), tolerance: expected * 1e-12);
        }
    }
}
