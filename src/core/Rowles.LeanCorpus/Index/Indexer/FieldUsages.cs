using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>Resolves, records and combines <see cref="FieldUsage"/> declarations (ADR060).</summary>
internal static class FieldUsages
{
    /// <summary>Every defined usage flag.</summary>
    internal const FieldUsage All = FieldUsage.Sort | FieldUsage.Facet;

    #region Resolution

    /// <summary>
    /// The declared usages a writer works with: every field the config schema maps or the index has
    /// recorded, with config mappings taking precedence, and index sort fields always including
    /// <see cref="FieldUsage.Sort"/>. An index sort field that is neither mapped nor recorded starts from the
    /// schema's default usage.
    /// </summary>
    internal static Dictionary<string, FieldUsage> Declare(
        IndexSchema? schema,
        IndexSort? indexSort,
        IReadOnlyDictionary<string, FieldUsage>? recorded)
    {
        var declared = recorded is null
            ? new Dictionary<string, FieldUsage>(StringComparer.Ordinal)
            : new Dictionary<string, FieldUsage>(recorded, StringComparer.Ordinal);
        if (schema is not null)
        {
            foreach (var (name, mapping) in schema.Mappings)
                declared[name] = mapping.Usage;
        }

        if (indexSort is not null)
        {
            foreach (SortField sortField in indexSort.Fields)
            {
                if (string.IsNullOrEmpty(sortField.FieldName))
                    continue;
                FieldUsage usage = declared.TryGetValue(sortField.FieldName, out FieldUsage known)
                    ? known
                    : schema?.DefaultUsage ?? FieldUsage.None;
                declared[sortField.FieldName] = usage | FieldUsage.Sort;
            }
        }

        return declared;
    }

    #endregion

    #region Combination

    /// <summary>
    /// The usages a merged segment can serve: for each field, only the usages every input segment that
    /// contains the field was written with. <see langword="null"/> when any input predates usage records.
    /// </summary>
    internal static Dictionary<string, FieldUsage>? Intersect(IEnumerable<IReadOnlyDictionary<string, FieldUsage>?> segments)
    {
        Dictionary<string, FieldUsage>? merged = null;
        foreach (var segment in segments)
        {
            if (segment is null)
                return null;
            merged ??= new Dictionary<string, FieldUsage>(StringComparer.Ordinal);
            foreach (var (field, usage) in segment)
                merged[field] = merged.TryGetValue(field, out FieldUsage existing) ? existing & usage : usage;
        }

        return merged ?? new Dictionary<string, FieldUsage>(StringComparer.Ordinal);
    }

    #endregion

    #region Inference

    /// <summary>
    /// The usages a segment written before usages were recorded can serve, from the doc values each
    /// indexed field holds. Migration records them so that a migrated index answers exactly as before.
    /// </summary>
    internal static Dictionary<string, FieldUsage> Infer(Segment.SegmentReader reader, IEnumerable<string> fieldNames)
    {
        var usages = new Dictionary<string, FieldUsage>(StringComparer.Ordinal);
        foreach (string field in fieldNames)
        {
            FieldUsage usage = FieldUsage.None;
            if (reader.HasSortedDocValues(field) || reader.HasBinaryDocValues(field))
                usage |= FieldUsage.Sort;
            if (reader.HasSortedSetDocValues(field))
                usage |= FieldUsage.Facet;
            if (reader.HasNumericDocValues(field) || reader.HasInt64DocValues(field)
                || reader.HasSortedNumericDocValues(field) || reader.HasSortedInt64DocValues(field))
            {
                usage |= FieldUsage.Sort | FieldUsage.Facet;
            }

            usages[field] = usage;
        }

        return usages;
    }

    /// <summary>The index-wide declaration for migrated segments: every usage any segment serves.</summary>
    internal static Dictionary<string, FieldUsage> Union(IEnumerable<IReadOnlyDictionary<string, FieldUsage>> segments)
    {
        var union = new Dictionary<string, FieldUsage>(StringComparer.Ordinal);
        foreach (var segment in segments)
        {
            foreach (var (field, usage) in segment)
                union[field] = union.GetValueOrDefault(field) | usage;
        }

        return union;
    }

    #endregion

    #region Description

    /// <summary>Readable form of a usage for messages and inspection output.</summary>
    internal static string Describe(FieldUsage usage)
        => usage == FieldUsage.None ? "None" : usage.ToString();

    #endregion
}
