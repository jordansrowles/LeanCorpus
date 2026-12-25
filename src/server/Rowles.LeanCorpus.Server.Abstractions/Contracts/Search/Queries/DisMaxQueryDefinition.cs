namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Scores each document by its best-matching clause, plus a tie-breaker share of the others.</summary>
/// <param name="Queries">The alternative clauses.</param>
/// <param name="TieBreaker">The share of non-best clause scores added, from 0 to 1.</param>
public sealed record DisMaxQueryDefinition(IReadOnlyList<QueryDefinition> Queries, float TieBreaker = 0f) : QueryDefinition;
