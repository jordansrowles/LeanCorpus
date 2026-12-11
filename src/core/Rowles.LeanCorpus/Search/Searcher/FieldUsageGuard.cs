using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Refuses queries that need a structure the index was not declared to build for a field (ADR060), so
/// a missing declaration fails with a clear message instead of treating every value as missing.
/// </summary>
internal static class FieldUsageGuard
{
    /// <summary>
    /// Throws <see cref="FieldUsageException"/> when a segment holds <paramref name="field"/> but wrote it
    /// without any of the <paramref name="accepted"/> usages. A segment without the field, or one written
    /// before usages were recorded, passes.
    /// </summary>
    internal static void Require(
        IReadOnlyList<SegmentReader> readers,
        string field,
        FieldUsage accepted,
        string operation)
    {
        if (string.IsNullOrEmpty(field))
            return;
        for (int i = 0; i < readers.Count; i++)
        {
            var usages = readers[i].Info.FieldUsages;
            if (usages is not null
                && usages.TryGetValue(field, out FieldUsage written)
                && (written & accepted) == 0)
            {
                throw new FieldUsageException(field, accepted, written, operation);
            }
        }
    }

    /// <summary>Checks every field-backed sort key.</summary>
    internal static void RequireSort(IReadOnlyList<SegmentReader> readers, IEnumerable<SortField> sorts)
    {
        foreach (SortField sort in sorts)
        {
            if (sort.Type is SortFieldType.Numeric or SortFieldType.Int64 or SortFieldType.String)
                Require(readers, sort.FieldName, FieldUsage.Sort, "sort");
        }
    }
}
