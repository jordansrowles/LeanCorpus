namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>Every alias, ordered by name.</summary>
public sealed record AliasesResponse(IReadOnlyList<IndexAlias> Aliases);
