using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

/// <summary>Deletes every document that matches a query.</summary>
/// <param name="Query">The query that selects documents. Vector, hybrid and more-like-this queries are refused.</param>
/// <param name="Refresh">Whether the deletion is visible to searches when the call returns.</param>
/// <param name="Durability">Durability required before acknowledgement.</param>
public sealed record DeleteByQueryRequest(
    QueryDefinition Query,
    bool Refresh = false,
    RequestedWriteDurability Durability = RequestedWriteDurability.Memory);
