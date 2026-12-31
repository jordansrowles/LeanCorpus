namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>How a telemetry series aggregates its readings within one interval.</summary>
public enum TelemetryInstrumentKind
{
    /// <summary>A running total; each point is the sum within the interval.</summary>
    Counter,

    /// <summary>A current value; each point is the last value seen in the interval.</summary>
    Gauge,

    /// <summary>A distribution; each point has a count, sum, range and approximate percentiles.</summary>
    Histogram,
}
