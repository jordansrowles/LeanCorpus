namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

/// <summary>Documents read by identifier from one snapshot.</summary>
/// <param name="Documents">One entry per requested identifier, in request order.</param>
/// <param name="CommitGeneration">The snapshot the documents were read from.</param>
public sealed record MultiGetResponse(IReadOnlyList<DocumentResponse> Documents, long? CommitGeneration);
