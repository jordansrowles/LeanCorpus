using System.Text.Json;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>A search that took at least the slow-query threshold.</summary>
/// <param name="ObservedUtc">When the search finished.</param>
/// <param name="IndexName">The index searched, by its own name when the search used an alias.</param>
/// <param name="Actor">The caller's subject.</param>
/// <param name="DurationMilliseconds">How long the search took.</param>
/// <param name="TotalHits">How many documents matched, or <see langword="null"/> when the search failed.</param>
/// <param name="FailureCode">The failure code when the search failed.</param>
/// <param name="Query">The query as JSON, or <see langword="null"/> when it is too large to keep.</param>
public sealed record SlowQueryEntry(
    DateTimeOffset ObservedUtc,
    string IndexName,
    string Actor,
    double DurationMilliseconds,
    long? TotalHits,
    string? FailureCode,
    JsonElement? Query);
