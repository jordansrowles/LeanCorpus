namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>Checks or applies a proposed schema for an existing index.</summary>
/// <remarks>
/// Only changes that need no reindex can be applied in place: new fields, new analysis chains and per-field
/// similarity.
/// </remarks>
/// <param name="IndexName">Customer-visible index name.</param>
/// <param name="Schema">The complete proposed schema.</param>
/// <param name="ConfirmationToken">Required to apply the schema; not needed to check it.</param>
public sealed record UpdateIndexSchemaRequest(string IndexName, IndexSchema Schema, string? ConfirmationToken = null);
