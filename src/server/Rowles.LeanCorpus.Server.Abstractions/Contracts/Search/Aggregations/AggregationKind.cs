namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>The metric computed by an aggregation.</summary>
public enum AggregationKind
{
    /// <summary>Count, minimum, maximum, sum and average of a numeric or date field.</summary>
    Stats,

    /// <summary>Fixed-width buckets over a numeric or date field.</summary>
    Histogram,

    /// <summary>An approximate distinct-value count of a numeric or date field.</summary>
    Cardinality,

    /// <summary>Approximate percentiles of a numeric or date field.</summary>
    Percentiles,

    /// <summary>The bounding box of a geo-point field.</summary>
    GeoBounds,

    /// <summary>The centroid of a geo-point field.</summary>
    GeoCentroid,
}
