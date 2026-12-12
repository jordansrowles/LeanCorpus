namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Thrown when a query sorts, collapses, groups, facets or aggregates on a field that the index was not
/// written to support for that use (ADR060).
/// </summary>
/// <remarks>
/// Declare the usage with <see cref="FieldMapping.Usage"/> in <see cref="IndexWriterConfig.Schema"/>.
/// Segments written before the declaration keep their structures, so documents written earlier must be
/// reindexed before the query can run.
/// </remarks>
public sealed class FieldUsageException : InvalidOperationException
{
    /// <summary>Initialises a new <see cref="FieldUsageException"/>.</summary>
    /// <param name="field">The field the query uses.</param>
    /// <param name="required">The usage the query needs.</param>
    /// <param name="written">The usage the field was written with in the first segment that lacks it.</param>
    /// <param name="operation">What the query does with the field, for example "sort".</param>
    public FieldUsageException(string field, FieldUsage required, FieldUsage written, string operation)
        : base(BuildMessage(field, required, written, operation))
    {
        Field = field;
        RequiredUsage = required;
        WrittenUsage = written;
    }

    /// <summary>Gets the field the query uses.</summary>
    public string Field { get; }

    /// <summary>Gets the usage the query needs.</summary>
    public FieldUsage RequiredUsage { get; }

    /// <summary>Gets the usage the field was written with.</summary>
    public FieldUsage WrittenUsage { get; }

    private static string BuildMessage(string field, FieldUsage required, FieldUsage written, string operation)
        => $"Cannot {operation} on field '{field}': it was indexed with usage {FieldUsages.Describe(written)}, " +
           $"which does not include {FieldUsages.Describe(required)}. Declare FieldUsage.{required} for '{field}' " +
           "in IndexWriterConfig.Schema and reindex the documents written before the declaration.";
}
