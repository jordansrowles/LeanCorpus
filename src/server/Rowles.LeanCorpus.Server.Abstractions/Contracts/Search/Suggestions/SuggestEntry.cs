namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>The options for one analysed token, best first.</summary>
public sealed record SuggestEntry(string Token, IReadOnlyList<SuggestOption> Options);
