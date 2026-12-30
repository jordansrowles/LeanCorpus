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
/// <param name="DateFormat">
/// How a DateTime field reads values: <see langword="null"/> for ISO 8601 strings, <c>epoch_millis</c> or
/// <c>epoch_seconds</c> for JSON integers, or a custom .NET exact format string. Query bounds use the same format.
/// </param>
/// <param name="DateResolution">The precision a DateTime field keeps.</param>
/// <param name="Normaliser">
/// For keyword fields, a normaliser applied to indexed values and query terms: <c>lowercase</c>,
/// <c>accent_folding</c>, <c>lowercase_accent_folding</c>, <c>text_folding</c>, <c>lowercase_text_folding</c>, or the name of a schema analysis chain that uses the
/// <c>keyword</c> tokeniser.
/// </param>
/// <param name="DocValues">
/// Whether a keyword, Boolean, numeric or date field keeps column-oriented doc values, which sorting and facets need.
/// <see langword="null"/> keeps the default, which is on. Other types do not accept the setting.
/// </param>
/// <param name="Similarity">For indexed text fields, the scoring model to use instead of BM25, for example <c>bm25l</c>.</param>
public sealed record IndexFieldDefinition(
    string Name,
    IndexFieldType Type,
    bool Indexed,
    bool Stored,
    bool MultiValued = false,
    string? Analyser = null,
    int? VectorDimensions = null,
    bool TermVectors = false,
    string? DateFormat = null,
    DateResolution DateResolution = DateResolution.Milliseconds,
    string? Normaliser = null,
    bool? DocValues = null,
    string? Similarity = null);
