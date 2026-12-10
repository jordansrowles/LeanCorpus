namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches terms within an edit distance of <paramref name="Value"/>.</summary>
/// <param name="Field">The keyword or text field.</param>
/// <param name="Value">The term, matched without analysis.</param>
/// <param name="MaxEdits">Maximum edit distance, from 0 to the configured fuzzy limit.</param>
public sealed record FuzzyQueryDefinition(string Field, string Value, int MaxEdits = 2) : QueryDefinition;
