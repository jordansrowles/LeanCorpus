namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches analysed text against several text fields.</summary>
/// <param name="Fields">The text fields to match; they must share an analyser for <see cref="MultiMatchType.CombinedFields"/>.</param>
/// <param name="Text">The text to analyse.</param>
/// <param name="Type">How the fields are scored.</param>
/// <param name="Operator">Whether any or every analysed term must match.</param>
/// <param name="TieBreaker">For <see cref="MultiMatchType.BestFields"/>, the share of non-best field scores added, from 0 to 1.</param>
public sealed record MultiMatchQueryDefinition(
    IReadOnlyList<string> Fields,
    string Text,
    MultiMatchType Type = MultiMatchType.BestFields,
    MatchOperator Operator = MatchOperator.Or,
    float TieBreaker = 0f) : QueryDefinition;
