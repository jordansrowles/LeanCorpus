namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>One change to an alias.</summary>
/// <param name="Kind">Add or remove.</param>
/// <param name="Alias">The alias name: ASCII letters, digits, underscores and hyphens, and not the name of an index.</param>
/// <param name="IndexName">The index the alias points at, or is removed from.</param>
public sealed record AliasAction(AliasActionKind Kind, string Alias, string IndexName);
