namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches documents that have any value in an indexed field.</summary>
public sealed record ExistsQueryDefinition(string Field) : QueryDefinition;
