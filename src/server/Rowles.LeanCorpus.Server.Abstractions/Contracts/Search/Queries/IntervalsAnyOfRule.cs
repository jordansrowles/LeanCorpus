namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches where any of the rules matches.</summary>
public sealed record IntervalsAnyOfRule(IReadOnlyList<IntervalsRule> Rules) : IntervalsRule;
