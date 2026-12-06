namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Evaluates how well an index ranks a set of queries with known relevant documents.</summary>
/// <param name="Requests">The rated queries.</param>
/// <param name="Metric">The metric to compute.</param>
/// <param name="K">How many top hits each query is judged on.</param>
/// <param name="RelevantRatingThreshold">The lowest rating that counts as relevant for the binary metrics.</param>
public sealed record RankEvaluationRequest(IReadOnlyList<RatedQuery> Requests, RankMetric Metric = RankMetric.PrecisionAtK, int K = 10, int RelevantRatingThreshold = 1);

/// <summary>A query and the ratings of documents it should find.</summary>
/// <param name="Id">The caller's identifier for the query, echoed in the results.</param>
/// <param name="Query">The query to run.</param>
/// <param name="Ratings">Graded ratings; documents without a rating count as not relevant.</param>
public sealed record RatedQuery(string Id, QueryDefinition Query, IReadOnlyList<RatedDocument> Ratings);

/// <summary>A document's graded relevance to a query; zero means not relevant.</summary>
public sealed record RatedDocument(string DocumentId, int Rating);
