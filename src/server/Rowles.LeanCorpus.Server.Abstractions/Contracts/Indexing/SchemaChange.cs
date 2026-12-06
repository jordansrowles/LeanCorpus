namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>One difference between an index schema and a proposed schema.</summary>
/// <param name="Kind">The kind of change.</param>
/// <param name="Name">The field or analysis chain name.</param>
/// <param name="RequiresReindex">Whether existing documents must be reindexed for the change to hold.</param>
/// <param name="Description">A human-readable description of the change.</param>
public sealed record SchemaChange(SchemaChangeKind Kind, string Name, bool RequiresReindex, string Description);
