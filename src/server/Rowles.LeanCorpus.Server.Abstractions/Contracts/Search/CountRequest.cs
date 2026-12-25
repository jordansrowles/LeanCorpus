namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Counts the documents that match a query.</summary>
/// <param name="Query">The query.</param>
/// <param name="SessionId">An open search session to count on, instead of the latest refreshed snapshot.</param>
public sealed record CountRequest(QueryDefinition Query, string? SessionId = null);
