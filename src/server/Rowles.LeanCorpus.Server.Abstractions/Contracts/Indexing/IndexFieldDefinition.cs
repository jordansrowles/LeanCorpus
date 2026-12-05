namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>Defines one immutable index field.</summary>
/// <param name="Name">Customer-visible field name.</param>
/// <param name="Type">Field type.</param>
/// <param name="Indexed">Whether the field participates in search.</param>
/// <param name="Stored">Whether the field is returned as stored content.</param>
/// <param name="MultiValued">Whether the field accepts multiple values.</param>
/// <param name="Analyser">Optional named analysis pipeline for text fields.</param>
/// <param name="VectorDimensions">Required dimension count for vector fields.</param>
/// <param name="TermVectors">
/// Whether an indexed text field keeps per-document term vectors, which more-like-this queries read. The engine writes
/// term vectors for the whole index when any field asks for them.
/// </param>
public sealed record IndexFieldDefinition(
    string Name,
    IndexFieldType Type,
    bool Indexed,
    bool Stored,
    bool MultiValued = false,
    string? Analyser = null,
    int? VectorDimensions = null,
    bool TermVectors = false);
