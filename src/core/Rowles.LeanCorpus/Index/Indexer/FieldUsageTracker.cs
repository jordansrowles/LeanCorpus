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
    private readonly HashSet<string> _configured;
    private readonly FieldUsage _defaultUsage;
    private readonly object _adoptLock = new();
    private int _version;

    private FieldUsageTracker(Dictionary<string, FieldUsage> declared, HashSet<string> configured, FieldUsage defaultUsage)
    {
        _usages = new ConcurrentDictionary<string, FieldUsage>(declared, StringComparer.Ordinal);
        _configured = configured;
        _defaultUsage = defaultUsage;
    }

    /// <summary>Creates the tracker for a writer from its config and the usages the index recorded.</summary>
    internal static FieldUsageTracker Create(IndexWriterConfig config, IReadOnlyDictionary<string, FieldUsage>? recorded)
    {
        ArgumentNullException.ThrowIfNull(config);
        var configured = new HashSet<string>(StringComparer.Ordinal);
        if (config.Schema is not null)
            configured.UnionWith(config.Schema.Mappings.Keys);
        return new FieldUsageTracker(
            FieldUsages.Declare(config.Schema, config.IndexSort, recorded),
            configured,
            config.Schema?.DefaultUsage ?? FieldUsage.None);
    }

    /// <summary>
    /// Changes whenever <see cref="Adopt"/> widens a usage, so writer threads know to drop the usages
    /// they cached. A buffer keeps the usage it started a field with, so its segment record stays true.
    /// </summary>
    internal int Version => Volatile.Read(ref _version);

    /// <summary>The usage a field is written with; the first sight of an undeclared field fixes it.</summary>
    internal FieldUsage Resolve(string field) => _usages.GetOrAdd(field, _defaultUsage);

    /// <summary>
    /// Learns the usages declared by content imported into the index, so later documents build the
    /// structures that content serves. A field the config schema maps keeps its configured usage; any
    /// other field takes the union of its current usage and the imported one.
    /// </summary>
    internal void Adopt(IReadOnlyDictionary<string, FieldUsage> imported)
    {
        ArgumentNullException.ThrowIfNull(imported);
        lock (_adoptLock)
        {
            bool changed = false;
            foreach (var (field, usage) in imported)
            {
                if (usage == FieldUsage.None && _usages.ContainsKey(field))
                    continue;
                if (_configured.Contains(field))
                    continue;

                bool known = _usages.TryGetValue(field, out FieldUsage before);
                FieldUsage after = _usages.AddOrUpdate(field, usage, (_, current) => current | usage);
                changed |= !known || after != before;
            }

            if (changed)
                Interlocked.Increment(ref _version);
        }
    }

    /// <summary>The usages to record with a commit.</summary>
    internal Dictionary<string, FieldUsage> Snapshot()
        => new(_usages, StringComparer.Ordinal);
}
