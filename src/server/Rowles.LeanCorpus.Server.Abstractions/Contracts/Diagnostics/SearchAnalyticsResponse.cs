using System.Text.Json;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>Search activity for one index since the server started or the index was created.</summary>
/// <param name="IndexName">The index.</param>
/// <param name="SinceUtc">When collection started.</param>
/// <param name="Searches">Searches that completed.</param>
/// <param name="ZeroHitSearches">Completed searches that matched nothing.</param>
/// <param name="FailedSearches">Searches refused or failed after admission.</param>
/// <param name="MeanDurationMilliseconds">The mean duration of completed searches.</param>
/// <param name="P50DurationMilliseconds">The median over the most recent completed searches.</param>
/// <param name="P95DurationMilliseconds">The 95th percentile over the most recent completed searches.</param>
/// <param name="MaxDurationMilliseconds">The longest completed search.</param>
/// <param name="TopZeroHitQueries">The most frequent queries that matched nothing, most frequent first.</param>
public sealed record SearchAnalyticsResponse(
    string IndexName,
    DateTimeOffset SinceUtc,
    long Searches,
    long ZeroHitSearches,
    long FailedSearches,
    double MeanDurationMilliseconds,
    double P50DurationMilliseconds,
    double P95DurationMilliseconds,
    double MaxDurationMilliseconds,
    IReadOnlyList<QueryFrequency> TopZeroHitQueries);

/// <summary>A query and how often it was run.</summary>
public sealed record QueryFrequency(JsonElement Query, long Count);
