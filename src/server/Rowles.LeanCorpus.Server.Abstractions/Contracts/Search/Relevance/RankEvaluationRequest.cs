namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Evaluates how well an index ranks a set of queries with known relevant documents.</summary>
/// <param name="Requests">The rated queries.</param>
/// <param name="Metric">The metric to compute.</param>
/// <param name="K">How many top hits each query is judged on.</param>
/// <param name="RelevantRatingThreshold">The lowest rating that counts as relevant for the binary metrics.</param>
public sealed record RankEvaluationRequest(IReadOnlyList<RatedQuery> Requests, RankMetric Metric = RankMetric.PrecisionAtK, int K = 10, int RelevantRatingThreshold = 1);
