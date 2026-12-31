using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>
/// Fixed-size telemetry history: per series, the readings of the current interval plus a ring of closed intervals.
/// Recording is lock-free; only creating a new series, closing an interval and reading take a lock. Memory per series
/// is constant, so the whole history is bounded by the series limit and the number of retained intervals.
/// </summary>
internal sealed class TelemetryHistory
{
    /// <summary>Tag names kept on a series. Other tags are ignored, so free-form values never reach the history.</summary>
    internal static readonly string[] KeptTags =
        ["index", "operation", "outcome", "result", "kind", "phase", "reason", "route", "code", "type", "state", "origin", "target", "durable", "directory"];

    /// <summary>The value reported for a kept tag once an instrument has too many distinct series.</summary>
    internal const string OtherValue = "other";

    /// <summary>The most series one instrument may have before further tag combinations share one <c>other</c> series.</summary>
    internal const int MaximumSeriesPerInstrument = 64;

    private readonly object _lock = new();
    private readonly int _maximumSeries;
    private readonly DateTimeOffset[] _intervalStarts;
    private TelemetrySeriesState[] _series = [];
    private int _seriesCount;
    private long _dropped;
    private long _closed;

    internal TelemetryHistory(int maximumSeries, int intervals)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSeries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(intervals);
        _maximumSeries = maximumSeries;
        Intervals = intervals;
        _intervalStarts = new DateTimeOffset[intervals];
    }

    /// <summary>The number of closed intervals kept.</summary>
    internal int Intervals { get; }

    /// <summary>The number of series created.</summary>
    internal int SeriesCount => Volatile.Read(ref _seriesCount);

    /// <summary>Readings not kept because the series limit was reached.</summary>
    internal long DroppedReadings => Interlocked.Read(ref _dropped);

    /// <summary>The most memory the history can use at its limits.</summary>
    internal static long MemoryBudget(int maximumSeries, int intervals)
        => (long)maximumSeries * (intervals * TelemetrySeriesState.BytesPerInterval + TelemetrySeriesState.FixedBytes);

    /// <summary>Records one reading for <paramref name="instrument"/>.</summary>
    internal void Record(TelemetryInstrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        TelemetrySeriesState? series = instrument.Find(tags) ?? CreateSeries(instrument, tags);
        if (series is null)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        series.Add(value);
    }

    /// <summary>Closes the current interval, which started at <paramref name="intervalStartUtc"/>, into the history.</summary>
    internal void Close(DateTimeOffset intervalStartUtc)
    {
        lock (_lock)
        {
            int slot = (int)(_closed % Intervals);
            _intervalStarts[slot] = intervalStartUtc;
            TelemetrySeriesState[] series = _series;
            for (int i = 0; i < _seriesCount; i++)
                series[i].Close(slot);
            _closed++;
        }
    }

    /// <summary>Returns the retained readings of every series whose instrument name starts with <paramref name="prefix"/>.</summary>
    internal IReadOnlyList<TelemetrySeries> Read(string? prefix, DateTimeOffset? sinceUtc)
    {
        lock (_lock)
        {
            long first = Math.Max(0, _closed - Intervals);
            List<TelemetrySeries> result = [];
            for (int i = 0; i < _seriesCount; i++)
            {
                TelemetrySeriesState series = _series[i];
                if (prefix is { Length: > 0 } && !series.Instrument.Name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                List<TelemetryPoint> points = [];
                for (long interval = first; interval < _closed; interval++)
                {
                    int slot = (int)(interval % Intervals);
                    if (sinceUtc is { } since && _intervalStarts[slot] < since)
                        continue;
                    if (series.Point(slot, _intervalStarts[slot]) is { } point)
                        points.Add(point);
                }
                if (points.Count > 0)
                    result.Add(new TelemetrySeries(series.Instrument.Meter, series.Instrument.Name, series.Instrument.Unit, series.Instrument.ContractKind, series.Tags, points, series.Instrument.Version));
            }
            return result;
        }
    }

    private TelemetrySeriesState? CreateSeries(TelemetryInstrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        lock (_lock)
        {
            // Another thread may have created it while this one waited.
            if (instrument.Find(tags) is { } existing)
                return existing;
            bool overflow = instrument.SeriesCount >= MaximumSeriesPerInstrument;
            if (overflow && instrument.Other is { } other)
                return other;
            if (_seriesCount >= _maximumSeries)
                return null;

            List<string> keys = [];
            List<object?> values = [];
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (!IsKept(tag.Key) || keys.Contains(tag.Key))
                    continue;
                keys.Add(tag.Key);
                values.Add(overflow ? OtherValue : tag.Value);
            }
            var series = new TelemetrySeriesState(instrument, [.. keys], [.. values], Intervals);
            if (_seriesCount == _series.Length)
                Array.Resize(ref _series, Math.Min(_maximumSeries, Math.Max(16, _series.Length * 2)));
            _series[_seriesCount] = series;
            Volatile.Write(ref _seriesCount, _seriesCount + 1);
            if (overflow)
                instrument.Other = series;
            else
                instrument.Add(series);
            return series;
        }
    }

    internal static bool IsKept(string key)
    {
        foreach (string kept in KeptTags)
        {
            if (string.Equals(kept, key, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
