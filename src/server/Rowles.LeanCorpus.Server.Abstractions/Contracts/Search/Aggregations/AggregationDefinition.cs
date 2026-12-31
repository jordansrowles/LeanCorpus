namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Requests one metric over every document that matches the query.</summary>
/// <param name="Name">The result name, unique within the request.</param>
/// <param name="Field">The field to aggregate.</param>
/// <param name="Kind">The metric.</param>
/// <param name="Interval">The bucket width for <see cref="AggregationKind.Histogram"/>; in milliseconds for date fields.</param>
/// <param name="Percentiles">The percentiles for <see cref="AggregationKind.Percentiles"/>; 50, 90, 95 and 99 when omitted.</param>
public sealed record AggregationDefinition(
    string Name,
    string Field,
    AggregationKind Kind,
    double? Interval = null,
    IReadOnlyList<double>? Percentiles = null);
