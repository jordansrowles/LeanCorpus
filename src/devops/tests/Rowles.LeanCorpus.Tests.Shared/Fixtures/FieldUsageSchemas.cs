using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Shared.Fixtures;

/// <summary>
/// Schemas for tests that sort, facet, collapse or aggregate on fields they do not map one by one.
/// </summary>
public static class FieldUsageSchemas
{
    /// <summary>
    /// A new schema that declares every unmapped field sortable and facetable, so the writer builds every
    /// doc values structure the field type supports.
    /// </summary>
    public static IndexSchema SortAndFacet => new() { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet };
}
