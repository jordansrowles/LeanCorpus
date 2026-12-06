namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Rescores the matches of <paramref name="Query"/> with a numeric field value.</summary>
/// <param name="Query">The query whose matches are rescored.</param>
/// <param name="Field">An indexed Int64, Double or DateTime field.</param>
/// <param name="Mode">How the field value is combined with the score.</param>
public sealed record FunctionScoreQueryDefinition(QueryDefinition Query, string Field, FunctionScoreMode Mode = FunctionScoreMode.Multiply) : QueryDefinition;
