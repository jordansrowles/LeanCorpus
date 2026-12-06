namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>The mean metric over the queries that ran, and each query's result.</summary>
public sealed record RankEvaluationResponse(RankMetric Metric, double Score, IReadOnlyList<RankEvaluationQueryResult> Details);

/// <summary>One rated query's metric and the top hits that had no rating.</summary>
/// <param name="Id">The query identifier from the request.</param>
/// <param name="Score">The metric for this query, or zero when it failed.</param>
/// <param name="UnratedDocuments">Top hits the request did not rate, which may hide relevant results.</param>
/// <param name="Failure">Why the query could not run; failed queries are left out of the mean.</param>
public sealed record RankEvaluationQueryResult(string Id, double Score, IReadOnlyList<string> UnratedDocuments, Common.ApiFailure? Failure = null);
