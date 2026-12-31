namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Fuses the rankings of several queries, typically one lexical and one vector, with reciprocal rank fusion.</summary>
/// <param name="Queries">The queries whose rankings are fused.</param>
/// <param name="RankConstant">The fusion constant <c>k</c>; larger values flatten the contribution of top ranks.</param>
public sealed record HybridQueryDefinition(IReadOnlyList<QueryDefinition> Queries, int RankConstant = 60) : QueryDefinition;
