namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Matches the analysed terms of <paramref name="Text"/> within <paramref name="MaxGaps"/> positions.</summary>
/// <param name="Text">The text, analysed with the field's analyser.</param>
/// <param name="Ordered">Whether the terms must appear in order.</param>
/// <param name="MaxGaps">The most positions allowed between terms, or -1 for no limit.</param>
public sealed record IntervalsMatchRule(string Text, bool Ordered = true, int MaxGaps = 0) : IntervalsRule;
