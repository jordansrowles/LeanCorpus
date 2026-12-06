namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Suggestions for each analysed input token; completion returns one entry for the last token.</summary>
public sealed record SuggestResponse(IReadOnlyList<SuggestEntry> Entries);
