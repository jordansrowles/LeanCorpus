namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>One histogram bucket: values from <paramref name="From"/> (inclusive) up to <paramref name="To"/>.</summary>
public sealed record AggregationBucket(double From, double To, long Count);
