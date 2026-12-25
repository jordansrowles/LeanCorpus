using System.Reflection;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Fails when a setting is added without deciding how its effect is tested. Some settings were once read by
/// nothing, and no test noticed. Before adding a name here, write a test that fails when the engine ignores
/// the setting, for example in <see cref="SettingEffectTests"/>. Reading the property back is not enough.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Index)]
public sealed class SettingCoverageTests
{
    private static readonly Dictionary<Type, string[]> TestedSettings = new()
    {
        [typeof(IndexWriterConfig)] =
        [
            "AcceptAnalysisIdentityChanges", "BKDMaxLeafSize", "BuildHnswOnFlush", "CharFilters", "CodecCatalog",
            "CompatibilityMode", "CompressionPolicy", "DefaultAnalyser", "DeletionPolicy", "DurableCommits",
            "FieldAnalysers", "HnswBuildConfig", "HnswSeed", "IndexingConcurrency", "IndexSort", "MaxBufferedDocs",
            "MaxConcurrentFlushes", "MaxConcurrentMerges", "MaxPendingMergeBytes", "MaxQueuedBytes", "MaxQueuedDocs",
            "MaxTokensPerDocument", "MergePolicy", "MergeThreshold", "MergeThrottleSegments", "Metrics",
            "NormaliseVectors", "RamBufferSizeMB", "RamPerThreadHardLimitMB", "RepeatedValuePositionGap", "Schema", "Similarity",
            "SoftDeleteRetentionSeconds", "SoftDeletesEnabled", "StopWords", "StoredFieldBlockSize", "StorePayloads",
            "StoreTermVectors", "StoreTraceLevel", "TokenBudgetPolicy", "UseCompoundFile",
        ],
        [typeof(IndexSearcherConfig)] =
        [
            "CodecCatalog", "CompatibilityMode", "DamagedFilePolicy", "EnableBlockMaxWand", "EnableQueryCache",
            "FileCheckMegabytesPerSecond", "FileCheckMode", "FileDamaged", "MaxCachedSegmentReaderBytes",
            "MaxCachedSegmentReaders", "MaxConcurrency", "MaxExactFacetBuckets", "Metrics", "ParallelSearch",
            "PerFieldSimilarities", "QueryCacheMaxEntries", "SearchAnalytics", "Similarity", "SlowQueryLog",
        ],
        [typeof(TieredMergePolicy)] =
            ["DeletesPctAllowed", "FloorSegmentMB", "MaxMergeAtOnce", "MaxMergedSegmentMB", "SegmentsPerTier"],
        [typeof(IndexCheckOptions)] =
        [
            "Catalog", "Deep", "IncludeOptionalSidecars", "IncludeOrphans", "VerifyDocValues", "VerifyHnsw",
            "VerifyPostings", "VerifyStoredFields", "VerifyVectors",
        ],
        [typeof(IndexCompatibilityOptions)] =
            ["AllowSupportedOlderFormats", "Catalog", "DeepValidation", "RequireCurrentFormats"],
        [typeof(SearchSessionOptions)] =
        [
            "CursorIntegrityKey", "LimitPolicy", "MaximumConcurrentSessions", "MaximumCursorBytes", "MaximumLifetime",
            "MaximumRetainedBytes", "MaximumRetainedGenerations", "TimeProvider",
        ],
    };

    private static readonly Dictionary<string, string> SettingsWithoutAnEffect = new()
    {
        ["IndexWriterConfig.AnalyserInternCacheSize"] = "Obsolete. The analyser no longer creates strings to cache.",
        ["IndexWriterConfig.PostingsSkipInterval"] = "Obsolete. Skip points are always 128 documents apart.",
        ["IndexWriterConfig.TrackSequenceNumbers"] = "Obsolete, removed in 5.0.",
        ["IndexWriterConfig.VectorQuantisation"] = "Only None can still be written; other values are refused.",
        ["IndexCheckOptions.VerifyLiveDocs"] = "Live-doc files are always checked.",
    };

    [Fact(DisplayName = "Setting coverage: Every setting has an effect test or a reason not to")]
    public void EverySetting_IsAccountedFor()
    {
        foreach (var (type, tested) in TestedSettings)
        {
            var exempt = SettingsWithoutAnEffect.Keys.Where(name => name.StartsWith(type.Name + ".", StringComparison.Ordinal))
                .Select(name => name[(type.Name.Length + 1)..]);
            var actual = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(static property => property.SetMethod is { IsPublic: true })
                .Select(static property => property.Name);

            Assert.Equal(tested.Concat(exempt).Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        }
    }
}
