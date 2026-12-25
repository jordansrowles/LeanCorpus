namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>An alias and the index it resolves to.</summary>
public sealed record IndexAlias(string Alias, string IndexName);
