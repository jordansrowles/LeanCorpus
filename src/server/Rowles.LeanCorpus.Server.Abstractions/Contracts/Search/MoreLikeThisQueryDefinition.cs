namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Finds documents similar to an existing document, using the terms of its text fields.</summary>
/// <param name="DocumentId">The document to find neighbours of; it is excluded from the results.</param>
/// <param name="Fields">The stored text fields whose terms are used.</param>
/// <param name="MaxQueryTerms">The largest number of terms selected, up to the configured limit.</param>
/// <param name="MinTermFrequency">The minimum frequency of a term in the source document.</param>
/// <param name="MinDocumentFrequency">The minimum number of documents a term must occur in.</param>
/// <param name="MinWordLength">The shortest term considered.</param>
public sealed record MoreLikeThisQueryDefinition(
    string DocumentId,
    IReadOnlyList<string> Fields,
    int MaxQueryTerms = 25,
    int MinTermFrequency = 1,
    int MinDocumentFrequency = 1,
    int MinWordLength = 3) : QueryDefinition;
