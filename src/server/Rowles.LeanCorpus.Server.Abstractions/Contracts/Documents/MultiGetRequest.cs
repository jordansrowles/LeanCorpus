namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

/// <summary>Reads several documents by identifier from one snapshot.</summary>
/// <param name="DocumentIds">The identifiers, answered in the same order.</param>
public sealed record MultiGetRequest(IReadOnlyList<string> DocumentIds);
