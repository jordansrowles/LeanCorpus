using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>
/// One series: an instrument with fixed tag values. The current interval accumulates with interlocked operations, so
/// recording never blocks or allocates; closing an interval moves it into fixed-size ring arrays.
/// </summary>
internal sealed class TelemetrySeriesState
{
    /// <summary>Exponential buckets per doubling of the value: about 19% wide, so percentiles are within that.</summary>
    private const int BucketsPerOctave = 4;

    /// <summary>The smallest bucketed value is 2^-10 (about 0.001); smaller positive values share the first bucket.</summary>
    private const int LowestOctave = -10;

    /// <summary>The largest bucketed value is 2^30 (about 10^9); larger values share the last bucket.</summary>
    private const int Octaves = 40;

    private const int BucketCount = Octaves * BucketsPerOctave + 2;

    /// <summary>History memory per retained interval: count, value, presence and the distribution figures.</summary>
    internal const int BytesPerInterval = 8 + 8 + 1 + 5 * 8;

    /// <summary>Memory per series besides its intervals: the current distribution and bookkeeping.</summary>
    internal const int FixedBytes = BucketCount * 8 + 256;

    private readonly string[] _keys;
    private readonly object?[] _values;

    private long _count;
    private double _sum;
    private double _total;
    private double _last;
    private double _minimum = double.PositiveInfinity;
    private double _maximum = double.NegativeInfinity;
    private int _seen;
    private readonly long[]? _buckets;

    private readonly long[] _counts;
    private readonly double[] _intervalValues;
    private readonly bool[] _present;
    private readonly double[]? _minimums;
    private readonly double[]? _maximums;
    private readonly double[]? _p50;
    private readonly double[]? _p95;
    private readonly double[]? _p99;

    internal TelemetrySeriesState(TelemetryInstrument instrument, string[] keys, object?[] values, int intervals)
    {
        Instrument = instrument;
        _keys = keys;
        _values = values;
        var tags = new Dictionary<string, string>(keys.Length, StringComparer.Ordinal);
        for (int i = 0; i < keys.Length; i++)
            tags[keys[i]] = values[i]?.ToString() ?? string.Empty;
        Tags = tags;
        _counts = new long[intervals];
        _intervalValues = new double[intervals];
        _present = new bool[intervals];
        if (instrument.Aggregation == TelemetryAggregation.Distribution)
        {
            _buckets = new long[BucketCount];
            _minimums = new double[intervals];
            _maximums = new double[intervals];
            _p50 = new double[intervals];
            _p95 = new double[intervals];
            _p99 = new double[intervals];
        }
    }

    internal TelemetryInstrument Instrument { get; }

    internal IReadOnlyDictionary<string, string> Tags { get; }

    /// <summary>Whether <paramref name="tags"/> carries exactly this series' kept tag values.</summary>
    internal bool Matches(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        int matched = 0;
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (!TelemetryHistory.IsKept(tag.Key))
                continue;
            int index = Array.IndexOf(_keys, tag.Key);
            if (index < 0 || !Equals(_values[index], tag.Value))
                return false;
            matched++;
        }
        return matched == _keys.Length;
    }

    /// <summary>Adds one reading to the current interval.</summary>
    internal void Add(double value)
    {
        if (!double.IsFinite(value))
            return;
        Interlocked.Increment(ref _count);
        switch (Instrument.Aggregation)
        {
            case TelemetryAggregation.Sum:
                AddTo(ref _sum, value);
                break;
            case TelemetryAggregation.RunningTotal:
                AddTo(ref _total, value);
                Volatile.Write(ref _seen, 1);
                break;
            case TelemetryAggregation.Last:
                Volatile.Write(ref _last, value);
                break;
            default:
                AddTo(ref _sum, value);
                Lower(ref _minimum, value);
                Raise(ref _maximum, value);
                Interlocked.Increment(ref _buckets![BucketOf(value)]);
                break;
        }
    }

    /// <summary>Moves the current interval into <paramref name="slot"/> and starts a new one.</summary>
    internal void Close(int slot)
    {
        long count = Interlocked.Exchange(ref _count, 0);
        _counts[slot] = count;
        switch (Instrument.Aggregation)
        {
            case TelemetryAggregation.Sum:
                _intervalValues[slot] = Interlocked.Exchange(ref _sum, 0);
                _present[slot] = count > 0;
                break;
            case TelemetryAggregation.RunningTotal:
                _intervalValues[slot] = Volatile.Read(ref _total);
                _present[slot] = Volatile.Read(ref _seen) != 0;
                break;
            case TelemetryAggregation.Last:
                _intervalValues[slot] = Volatile.Read(ref _last);
                _present[slot] = count > 0;
                break;
            default:
                _intervalValues[slot] = Interlocked.Exchange(ref _sum, 0);
                double minimum = Interlocked.Exchange(ref _minimum, double.PositiveInfinity);
                double maximum = Interlocked.Exchange(ref _maximum, double.NegativeInfinity);
                Span<long> buckets = stackalloc long[BucketCount];
                long total = 0;
                for (int i = 0; i < BucketCount; i++)
                    total += buckets[i] = Interlocked.Exchange(ref _buckets![i], 0);
                _present[slot] = total > 0;
                _minimums![slot] = minimum;
                _maximums![slot] = maximum;
                _p50![slot] = Percentile(buckets, total, 0.50, minimum, maximum);
                _p95![slot] = Percentile(buckets, total, 0.95, minimum, maximum);
                _p99![slot] = Percentile(buckets, total, 0.99, minimum, maximum);
                break;
        }
    }

    /// <summary>The point for <paramref name="slot"/>, or <see langword="null"/> when the interval had no reading.</summary>
    internal TelemetryPoint? Point(int slot, DateTimeOffset startUtc)
    {
        if (!_present[slot])
            return null;
        return Instrument.Aggregation == TelemetryAggregation.Distribution
            ? new TelemetryPoint(startUtc, _intervalValues[slot], _counts[slot], _minimums![slot], _maximums![slot], _p50![slot], _p95![slot], _p99![slot])
            : new TelemetryPoint(startUtc, _intervalValues[slot], _counts[slot]);
    }

    #region Distribution

    internal static int BucketOf(double value)
    {
        if (value <= 0)
            return 0;
        int bucket = (int)Math.Floor((Math.Log2(value) - LowestOctave) * BucketsPerOctave) + 1;
        return Math.Clamp(bucket, 1, BucketCount - 1);
    }

    /// <summary>The geometric middle of <paramref name="bucket"/>.</summary>
    internal static double MiddleOf(int bucket)
        => bucket == 0 ? 0 : Math.Pow(2, LowestOctave + (bucket - 0.5) / BucketsPerOctave);

    private static double Percentile(ReadOnlySpan<long> buckets, long total, double quantile, double minimum, double maximum)
    {
        if (total == 0)
            return 0;
        long rank = Math.Max(1, (long)Math.Ceiling(quantile * total));
        long seen = 0;
        for (int i = 0; i < buckets.Length; i++)
        {
            seen += buckets[i];
            if (seen >= rank)
                return Math.Clamp(MiddleOf(i), minimum, maximum);
        }
        return maximum;
    }

    #endregion

    #region Interlocked doubles

    private static void AddTo(ref double target, double value)
    {
        double initial, computed;
        do
        {
            initial = Volatile.Read(ref target);
            computed = initial + value;
        }
        while (Interlocked.CompareExchange(ref target, computed, initial) != initial); // NOSONAR S1244: compare-and-swap compares the exact value it read
    }

    private static void Lower(ref double target, double value)
    {
        double initial;
        do
        {
            initial = Volatile.Read(ref target);
            if (value >= initial)
                return;
        }
        while (Interlocked.CompareExchange(ref target, value, initial) != initial); // NOSONAR S1244: compare-and-swap compares the exact value it read
    }

    private static void Raise(ref double target, double value)
    {
        double initial;
        do
        {
            initial = Volatile.Read(ref target);
            if (value <= initial)
                return;
        }
        while (Interlocked.CompareExchange(ref target, value, initial) != initial); // NOSONAR S1244: compare-and-swap compares the exact value it read
    }

    #endregion
}
