using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>Starts copying documents from one index into another existing index.</summary>
/// <param name="SourceIndex">The index to read.</param>
/// <param name="DestinationIndex">The index to write; documents with the same identifier are replaced.</param>
/// <param name="Query">Only documents that match; all documents when null.</param>
/// <param name="BatchSize">Documents per read and write batch.</param>
/// <param name="SwapAlias">An alias to point at the destination, atomically, once the copy succeeds.</param>
public sealed record StartReindexRequest(string SourceIndex, string DestinationIndex, QueryDefinition? Query = null, int BatchSize = 500, string? SwapAlias = null);
