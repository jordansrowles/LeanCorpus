namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Returns only the best-scoring hit for each value of a keyword field.</summary>
/// <param name="Field">An indexed keyword field that keeps doc values.</param>
public sealed record CollapseDefinition(string Field);
