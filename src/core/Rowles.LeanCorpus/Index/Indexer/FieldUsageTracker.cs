using System.Collections.Concurrent;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// The field usages one writer works with (ADR060): those the config schema and the index declare,
/// plus every other field the writer meets, which takes the schema's default usage. A commit records
/// the whole set, so a later writer keeps the same structures without being given a schema.
/// </summary>
internal sealed class FieldUsageTracker
{
    private readonly ConcurrentDictionary<string, FieldUsage> _usages;
    private readonly FieldUsage _defaultUsage;

    private FieldUsageTracker(Dictionary<string, FieldUsage> declared, FieldUsage defaultUsage)
    {
        _usages = new ConcurrentDictionary<string, FieldUsage>(declared, StringComparer.Ordinal);
        _defaultUsage = defaultUsage;
    }

    /// <summary>Creates the tracker for a writer from its config and the usages the index recorded.</summary>
    internal static FieldUsageTracker Create(IndexWriterConfig config, IReadOnlyDictionary<string, FieldUsage>? recorded)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new FieldUsageTracker(
            FieldUsages.Declare(config.Schema, config.IndexSort, recorded),
            config.Schema?.DefaultUsage ?? FieldUsage.None);
    }

    /// <summary>The usage a field is written with; the first sight of an undeclared field fixes it.</summary>
    internal FieldUsage Resolve(string field) => _usages.GetOrAdd(field, _defaultUsage);

    /// <summary>The usages to record with a commit.</summary>
    internal Dictionary<string, FieldUsage> Snapshot()
        => new(_usages, StringComparer.Ordinal);
}
