namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches what <paramref name="Filter"/> matches, giving every match the same score.</summary>
public sealed record ConstantScoreQueryDefinition(QueryDefinition Filter, float Score = 1f) : QueryDefinition;
