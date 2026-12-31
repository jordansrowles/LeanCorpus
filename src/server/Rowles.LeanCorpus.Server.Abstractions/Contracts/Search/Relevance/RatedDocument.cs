namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>A document's graded relevance to a query; zero means not relevant.</summary>
public sealed record RatedDocument(string DocumentId, int Rating);
