namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Suggestions for each analysed input token; completion returns one entry for the last token.</summary>
public sealed record SuggestResponse(IReadOnlyList<SuggestEntry> Entries);

/// <summary>The options for one analysed token, best first.</summary>
public sealed record SuggestEntry(string Token, IReadOnlyList<SuggestOption> Options);

/// <summary>One suggested term.</summary>
/// <param name="Text">The indexed term.</param>
/// <param name="DocumentFrequency">How many documents contain the term.</param>
/// <param name="Score">The ranking score: document frequency for completions, frequency over edit distance for corrections.</param>
/// <param name="EditDistance">The edit distance from the token, for spelling corrections.</param>
public sealed record SuggestOption(string Text, long DocumentFrequency, double Score, int? EditDistance = null);
