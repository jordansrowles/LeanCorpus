namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>One aggregation interval of a telemetry series.</summary>
/// <param name="StartUtc">When the interval started.</param>
/// <param name="Value">The sum for counters and histograms, or the last value for gauges.</param>
/// <param name="Count">The number of readings in the interval.</param>
/// <param name="Minimum">The smallest histogram reading, or <see langword="null"/> for other kinds.</param>
/// <param name="Maximum">The largest histogram reading, or <see langword="null"/> for other kinds.</param>
/// <param name="P50">The approximate median histogram reading.</param>
/// <param name="P95">The approximate 95th percentile histogram reading.</param>
/// <param name="P99">The approximate 99th percentile histogram reading.</param>
public sealed record TelemetryPoint(
    DateTimeOffset StartUtc,
    double Value,
    long Count,
    double? Minimum = null,
    double? Maximum = null,
    double? P50 = null,
    double? P95 = null,
    double? P99 = null);
