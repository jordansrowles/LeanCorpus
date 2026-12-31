namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>Switches telemetry collection on or off.</summary>
/// <param name="Enabled">Whether collection should be on. Switching it off discards the collected history.</param>
public sealed record SetTelemetryRequest(bool Enabled);
