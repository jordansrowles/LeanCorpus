namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>Compares an index's schema with a proposed schema.</summary>
/// <param name="IndexName">Customer-visible index name.</param>
/// <param name="Compatible">Whether the proposed schema can be applied in place, without a reindex.</param>
/// <param name="Changes">Every difference, in name order.</param>
/// <param name="CurrentSchemaHash">The current schema hash.</param>
/// <param name="ProposedSchemaHash">The hash the proposed schema would have.</param>
/// <param name="Applied">Whether the proposed schema was applied.</param>
public sealed record SchemaCompatibilityResponse(
    string IndexName,
    bool Compatible,
    IReadOnlyList<SchemaChange> Changes,
    string CurrentSchemaHash,
    string ProposedSchemaHash,
    bool Applied = false);
