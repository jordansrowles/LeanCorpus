using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>Derives what a field supports from its type and settings; the executor enforces the same rules.</summary>
internal static class FieldCapabilityRules
{
    internal static IndexFieldCapabilities For(IndexFieldDefinition field) => new(
        Searchable: field.Indexed && field.Type != IndexFieldType.Binary,
        Retrievable: field.Stored,
        Sortable: IsSortable(field),
        Aggregatable: IsAggregatable(field),
        Highlightable: field.Indexed && field.Stored && field.Type == IndexFieldType.Text,
        MoreLikeThis: field.TermVectors);

    internal static IReadOnlyDictionary<string, IndexFieldCapabilities> For(IndexSchema schema) =>
        schema.Fields.ToDictionary(field => field.Name, For, StringComparer.Ordinal);

    /// <summary>Whether the field keeps doc values: on by default for scalar types that support them.</summary>
    internal static bool HasDocValues(IndexFieldDefinition field) =>
        field.Indexed && SupportsDocValuesSetting(field.Type) && field.DocValues != false;

    /// <summary>Whether a schema may set <see cref="IndexFieldDefinition.DocValues"/> on the type.</summary>
    internal static bool SupportsDocValuesSetting(IndexFieldType type) =>
        type is IndexFieldType.Keyword or IndexFieldType.Boolean or IndexFieldType.Int64 or IndexFieldType.Double or IndexFieldType.DateTime;

    internal static bool IsSortable(IndexFieldDefinition field) => HasDocValues(field);

    internal static bool IsAggregatable(IndexFieldDefinition field) => HasDocValues(field);
}
