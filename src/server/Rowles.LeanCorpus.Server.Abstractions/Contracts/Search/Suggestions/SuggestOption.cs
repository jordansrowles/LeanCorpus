namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>One suggested term.</summary>
/// <param name="Text">The indexed term.</param>
/// <param name="DocumentFrequency">How many documents contain the term.</param>
/// <param name="Score">The ranking score: document frequency for completions, frequency over edit distance for corrections.</param>
/// <param name="EditDistance">The edit distance from the token, for spelling corrections.</param>
public sealed record SuggestOption(string Text, long DocumentFrequency, double Score, int? EditDistance = null);
