namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>The result of a reindex operation.</summary>
/// <param name="Copied">Documents written to the destination.</param>
/// <param name="Failed">Documents the destination refused, for example because they do not fit its schema.</param>
/// <param name="FirstFailures">The first refusals, with their reasons.</param>
/// <param name="SwappedAlias">The alias now pointing at the destination, when one was requested.</param>
public sealed record ReindexResult(long Copied, long Failed, IReadOnlyList<Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents.BulkDocumentResult> FirstFailures, string? SwappedAlias = null);
