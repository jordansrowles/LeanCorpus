namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>The mean metric over the queries that ran, and each query's result.</summary>
public sealed record RankEvaluationResponse(RankMetric Metric, double Score, IReadOnlyList<RankEvaluationQueryResult> Details);
