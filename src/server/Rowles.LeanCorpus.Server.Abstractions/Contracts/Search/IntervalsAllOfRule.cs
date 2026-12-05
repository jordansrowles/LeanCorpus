namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches where every rule matches within <paramref name="MaxGaps"/> positions.</summary>
/// <param name="Rules">The rules.</param>
/// <param name="Ordered">Whether the rules must match in order.</param>
/// <param name="MaxGaps">The most positions allowed between rules, or -1 for no limit.</param>
public sealed record IntervalsAllOfRule(IReadOnlyList<IntervalsRule> Rules, bool Ordered = true, int MaxGaps = -1) : IntervalsRule;
