using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

/// <summary>The result of a delete-by-query.</summary>
/// <param name="Deleted">How many documents matched and were deleted.</param>
/// <param name="Acknowledged">Whether the requested durability was met.</param>
/// <param name="CommitGeneration">The commit that holds the deletion, or the visible generation.</param>
/// <param name="WriteToken">A token for read-your-writes searches, when anything was deleted.</param>
public sealed record DeleteByQueryResponse(int Deleted, bool Acknowledged, long? CommitGeneration, WriteToken? WriteToken);
