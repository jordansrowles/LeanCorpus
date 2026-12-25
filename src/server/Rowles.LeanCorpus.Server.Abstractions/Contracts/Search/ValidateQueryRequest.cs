namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Checks a query against an index schema and the server limits without running it.</summary>
public sealed record ValidateQueryRequest(QueryDefinition Query);
