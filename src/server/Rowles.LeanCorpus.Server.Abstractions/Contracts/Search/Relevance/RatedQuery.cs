namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>A query and the ratings of documents it should find.</summary>
/// <param name="Id">The caller's identifier for the query, echoed in the results.</param>
/// <param name="Query">The query to run.</param>
/// <param name="Ratings">Graded ratings; documents without a rating count as not relevant.</param>
public sealed record RatedQuery(string Id, QueryDefinition Query, IReadOnlyList<RatedDocument> Ratings);
