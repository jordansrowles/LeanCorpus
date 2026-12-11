using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// What an index uses a field for beyond matching. The writer chooses the structures each usage needs,
/// so a field only pays for the features it is declared for (ADR060).
/// </summary>
/// <remarks>
/// Matching, ranges, phrases and stored values need no declaration: they follow the field type, its
/// <see cref="Rowles.LeanCorpus.Document.Fields.FieldIndexOptions"/> and whether the value is stored.
/// Declare usages with <see cref="FieldMapping.Usage"/> in <see cref="IndexWriterConfig.Schema"/>.
/// The index records them with each commit, so a writer opened later without a schema keeps them.
/// </remarks>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<FieldUsage>))]
public enum FieldUsage
{
    /// <summary>Matching only: no sort or facet structures are written.</summary>
    None = 0,

    /// <summary>
    /// Sorting, collapsing and grouping. A string field writes one sortable value per document; a
    /// numeric field writes numeric doc values.
    /// </summary>
    Sort = 1,

    /// <summary>
    /// Facet counts and aggregations. A string field writes every value per document; a numeric field
    /// writes numeric doc values.
    /// </summary>
    Facet = 2,
}
