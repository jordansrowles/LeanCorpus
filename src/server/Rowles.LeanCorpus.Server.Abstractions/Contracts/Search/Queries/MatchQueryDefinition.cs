namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Analyses <paramref name="Text"/> with the field's analyser and matches the resulting terms.</summary>
/// <param name="Field">The text or keyword field to match.</param>
/// <param name="Text">The text to analyse.</param>
/// <param name="Operator">Whether any or every analysed term must match.</param>
/// <param name="MinimumShouldMatch">For <see cref="MatchOperator.Or"/>, the minimum number of terms that must match.</param>
/// <param name="Fuzziness">Maximum edit distance per term, from 0 (exact) to the configured fuzzy limit.</param>
public sealed record MatchQueryDefinition(
    string Field,
    string Text,
    MatchOperator Operator = MatchOperator.Or,
    int? MinimumShouldMatch = null,
    int Fuzziness = 0) : QueryDefinition;
