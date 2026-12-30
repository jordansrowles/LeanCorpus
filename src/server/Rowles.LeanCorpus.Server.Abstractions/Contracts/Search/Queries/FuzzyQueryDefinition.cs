namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>
/// Matches terms within an edit distance of <paramref name="Value"/>. An edit adds, removes or changes one letter, in every
/// language.
/// </summary>
/// <param name="Field">The keyword or text field.</param>
/// <param name="Value">The term, matched without analysis.</param>
/// <param name="MaxEdits">Maximum edit distance, from 0 to the configured fuzzy limit. Without it, the length of the term decides: 0 for one or two letters, 1 for three to five, and 2 for longer terms.</param>
public sealed record FuzzyQueryDefinition(string Field, string Value, int? MaxEdits = null) : QueryDefinition;
