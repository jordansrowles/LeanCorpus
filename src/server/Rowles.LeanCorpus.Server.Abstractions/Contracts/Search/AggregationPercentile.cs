namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>One requested percentile and its estimated value.</summary>
public sealed record AggregationPercentile(double Percentile, double Value);
