namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches positional rules over one text field, such as terms in order within a gap.</summary>
public sealed record IntervalsQueryDefinition(string Field, IntervalsRule Rule) : QueryDefinition;
