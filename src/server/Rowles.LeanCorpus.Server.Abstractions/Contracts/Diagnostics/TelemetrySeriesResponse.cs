namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>Collected telemetry readings. Empty, with <see cref="Enabled"/> <see langword="false"/>, while collection is off.</summary>
/// <param name="Enabled">Whether collection is on.</param>
/// <param name="CollectingSinceUtc">When the current collection started.</param>
/// <param name="IntervalMilliseconds">The width of one aggregation interval.</param>
/// <param name="Series">The series that match the request.</param>
public sealed record TelemetrySeriesResponse(
    bool Enabled,
    DateTimeOffset? CollectingSinceUtc,
    double IntervalMilliseconds,
    IReadOnlyList<TelemetrySeries> Series);
