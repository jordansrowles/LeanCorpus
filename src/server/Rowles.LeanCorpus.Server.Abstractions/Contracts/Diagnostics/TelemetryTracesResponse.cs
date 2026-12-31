namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>Recent span summaries, newest first. Empty, with <see cref="Enabled"/> <see langword="false"/>, while collection is off.</summary>
/// <param name="Enabled">Whether collection is on.</param>
/// <param name="Spans">The retained span summaries.</param>
public sealed record TelemetryTracesResponse(bool Enabled, IReadOnlyList<TelemetrySpan> Spans);
