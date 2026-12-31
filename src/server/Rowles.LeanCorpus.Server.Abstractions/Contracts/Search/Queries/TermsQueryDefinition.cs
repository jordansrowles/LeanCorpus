namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches documents whose field holds any of the given exact values.</summary>
/// <param name="Field">A keyword, Boolean or Int64 field.</param>
/// <param name="Values">The values; Int64 fields take invariant-culture integers.</param>
public sealed record TermsQueryDefinition(string Field, IReadOnlyList<string> Values) : QueryDefinition;
