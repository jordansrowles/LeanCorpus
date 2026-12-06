namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>
/// The result of one aggregation. Only the members that belong to its <see cref="Kind"/> are set, and the numeric
/// members are absent when no matching document had a value.
/// </summary>
/// <param name="Name">The requested name.</param>
/// <param name="Field">The aggregated field.</param>
/// <param name="Kind">The metric.</param>
/// <param name="Count">The number of values that contributed; for geo metrics the number of documents, and for cardinality the estimated distinct count.</param>
/// <param name="Min">The smallest value.</param>
/// <param name="Max">The largest value.</param>
/// <param name="Sum">The sum of the values.</param>
/// <param name="Average">The mean of the values.</param>
/// <param name="Buckets">The populated histogram buckets in ascending order.</param>
/// <param name="Cardinality">The estimated number of distinct values.</param>
/// <param name="Percentiles">The estimated percentiles.</param>
/// <param name="Bounds">The bounding box of a geo-point field.</param>
/// <param name="Centroid">The centroid of a geo-point field.</param>
public sealed record AggregationResult(
    string Name,
    string Field,
    AggregationKind Kind,
    long Count,
    double? Min = null,
    double? Max = null,
    double? Sum = null,
    double? Average = null,
    IReadOnlyList<AggregationBucket>? Buckets = null,
    double? Cardinality = null,
    IReadOnlyList<AggregationPercentile>? Percentiles = null,
    GeoBounds? Bounds = null,
    GeoCoordinate? Centroid = null);
