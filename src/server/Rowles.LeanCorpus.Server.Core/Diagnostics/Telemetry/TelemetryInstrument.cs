using System.Diagnostics.Metrics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>How a series aggregates readings within one interval.</summary>
internal enum TelemetryAggregation
{
    /// <summary>The sum of the interval's readings.</summary>
    Sum,

    /// <summary>A running total that is never reset, reported as its value at the end of the interval.</summary>
    RunningTotal,

    /// <summary>The last reading of the interval.</summary>
    Last,

    /// <summary>Count, sum, range and an exponential bucket distribution.</summary>
    Distribution,
}

/// <summary>An instrument the telemetry service listens to, with the series created for it so far.</summary>
internal sealed class TelemetryInstrument
{
    private volatile TelemetrySeriesState[] _series = [];

    internal TelemetryInstrument(string meter, string name, string? unit, TelemetryAggregation aggregation, string? version = null)
    {
        Version = version;
        Meter = meter;
        Name = name;
        Unit = unit;
        Aggregation = aggregation;
    }

    internal string? Version { get; }

    internal string Meter { get; }

    internal string Name { get; }

    internal string? Unit { get; }

    internal TelemetryAggregation Aggregation { get; }

    internal TelemetryInstrumentKind ContractKind => Aggregation switch
    {
        TelemetryAggregation.Sum => TelemetryInstrumentKind.Counter,
        TelemetryAggregation.Distribution => TelemetryInstrumentKind.Histogram,
        _ => TelemetryInstrumentKind.Gauge,
    };

    internal int SeriesCount => _series.Length;

    /// <summary>The series shared by tag combinations beyond the per-instrument limit.</summary>
    internal TelemetrySeriesState? Other { get; set; }

    /// <summary>
    /// Describes a published instrument, choosing how its readings aggregate from its type. <paramref name="meter"/>
    /// reports it under another meter name.
    /// </summary>
    internal static TelemetryInstrument From(Instrument instrument, string? meter = null)
    {
        TelemetryAggregation aggregation = instrument switch
        {
            Histogram<double> or Histogram<long> or Histogram<int> or Histogram<float> => TelemetryAggregation.Distribution,
            Counter<long> or Counter<int> or Counter<double> or Counter<float> => TelemetryAggregation.Sum,
            UpDownCounter<long> or UpDownCounter<int> or UpDownCounter<double> or UpDownCounter<float> => TelemetryAggregation.RunningTotal,
            // Observable instruments report their current value, and observable counters their cumulative total.
            _ => TelemetryAggregation.Last,
        };
        return new TelemetryInstrument(meter ?? instrument.Meter.Name, instrument.Name, instrument.Unit, aggregation, instrument.Meter.Version);
    }

    /// <summary>Finds the series for the kept tag values in <paramref name="tags"/> without allocating.</summary>
    internal TelemetrySeriesState? Find(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        TelemetrySeriesState[] series = _series;
        foreach (TelemetrySeriesState candidate in series)
        {
            if (candidate.Matches(tags))
                return candidate;
        }
        return series.Length >= TelemetryHistory.MaximumSeriesPerInstrument ? Other : null;
    }

    /// <summary>Adds a series; called under the history lock.</summary>
    internal void Add(TelemetrySeriesState series)
    {
        TelemetrySeriesState[] current = _series;
        var next = new TelemetrySeriesState[current.Length + 1];
        current.CopyTo(next, 0);
        next[^1] = series;
        _series = next;
    }
}
