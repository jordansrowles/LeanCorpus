namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>The readings of one instrument for one combination of tag values.</summary>
/// <param name="Meter">The meter that publishes the instrument.</param>
/// <param name="Instrument">The instrument name.</param>
/// <param name="Unit">The unit of the readings, when the instrument declares one.</param>
/// <param name="Kind">How readings aggregate.</param>
/// <param name="Tags">The kept tag values. Only a fixed set of tag names is kept; other tags are ignored.</param>
/// <param name="Points">The intervals with readings, oldest first.</param>
/// <param name="MeterVersion">Producer scope version when supplied.</param>
public sealed record TelemetrySeries(
    string Meter,
    string Instrument,
    string? Unit,
    TelemetryInstrumentKind Kind,
    IReadOnlyDictionary<string, string> Tags,
    IReadOnlyList<TelemetryPoint> Points,
    string? MeterVersion = null);
