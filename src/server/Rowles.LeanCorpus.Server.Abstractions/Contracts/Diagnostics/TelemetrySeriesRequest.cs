namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>Selects collected telemetry readings.</summary>
/// <param name="Instrument">Only series of instruments whose name starts with this prefix, or every series when <see langword="null"/>.</param>
/// <param name="SinceUtc">Only intervals that started at or after this time, or the whole retained history when <see langword="null"/>.</param>
public sealed record TelemetrySeriesRequest(string? Instrument = null, DateTimeOffset? SinceUtc = null);
