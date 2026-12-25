namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>
/// Changes aliases atomically: every action applies, in order, or none does. Removing an alias from one index and adding
/// it to another in one request swaps it with no moment where it resolves to neither.
/// </summary>
public sealed record UpdateAliasesRequest(IReadOnlyList<AliasAction> Actions);
