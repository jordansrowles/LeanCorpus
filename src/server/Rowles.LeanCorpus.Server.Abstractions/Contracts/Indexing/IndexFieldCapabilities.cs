namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>What a field supports, derived from its type and settings.</summary>
/// <param name="Searchable">Whether queries can match the field.</param>
/// <param name="Retrievable">Whether the field's value is returned with documents.</param>
/// <param name="Sortable">Whether results can be sorted by the field.</param>
/// <param name="Aggregatable">Whether facets and aggregations can read the field.</param>
/// <param name="Highlightable">Whether highlights can be produced from the field.</param>
/// <param name="MoreLikeThis">Whether more-like-this queries can read the field.</param>
public sealed record IndexFieldCapabilities(
    bool Searchable,
    bool Retrievable,
    bool Sortable,
    bool Aggregatable,
    bool Highlightable,
    bool MoreLikeThis);
