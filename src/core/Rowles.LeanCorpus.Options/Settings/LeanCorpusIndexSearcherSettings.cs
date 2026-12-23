using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Configuration.Settings;

/// <summary>Bindable <see cref="IndexSearcherConfig"/> settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusIndexSearcherSettings
{
    /// <summary>Gets or sets <see cref="IndexSearcherConfig.ParallelSearch"/>.</summary>
    public bool? ParallelSearch { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.MaxConcurrency"/>.</summary>
    public int? MaxConcurrency { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.EnableBlockMaxWand"/>.</summary>
    public bool? EnableBlockMaxWand { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.FileCheckMode"/>.</summary>
    public FileCheckMode? FileCheckMode { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.FileCheckMegabytesPerSecond"/>.</summary>
    public int? FileCheckMegabytesPerSecond { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.DamagedFilePolicy"/>.</summary>
    public DamagedFilePolicy? DamagedFilePolicy { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.MaxCachedSegmentReaders"/>.</summary>
    public int? MaxCachedSegmentReaders { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.MaxCachedSegmentReaderBytes"/>.</summary>
    public long? MaxCachedSegmentReaderBytes { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.MaxExactFacetBuckets"/>.</summary>
    public int? MaxExactFacetBuckets { get; set; }

    /// <summary>Gets or sets whether the query cache is enabled.</summary>
    public bool? EnableQueryCache { get; set; }

    /// <summary>Gets or sets the query cache capacity.</summary>
    public int? QueryCacheMaxEntries { get; set; }

    internal void Apply(IndexSearcherDefaultOptions target)
    {
        target.ParallelSearch = ParallelSearch ?? target.ParallelSearch;
        target.MaxConcurrency = MaxConcurrency ?? target.MaxConcurrency;
        target.EnableBlockMaxWand = EnableBlockMaxWand ?? target.EnableBlockMaxWand;
        target.FileCheckMode = FileCheckMode ?? target.FileCheckMode;
        target.FileCheckMegabytesPerSecond = FileCheckMegabytesPerSecond ?? target.FileCheckMegabytesPerSecond;
        target.DamagedFilePolicy = DamagedFilePolicy ?? target.DamagedFilePolicy;
        target.MaxCachedSegmentReaders = MaxCachedSegmentReaders ?? target.MaxCachedSegmentReaders;
        target.MaxCachedSegmentReaderBytes = MaxCachedSegmentReaderBytes ?? target.MaxCachedSegmentReaderBytes;
        target.MaxExactFacetBuckets = MaxExactFacetBuckets ?? target.MaxExactFacetBuckets;
        target.QueryCache.Enabled = EnableQueryCache ?? target.QueryCache.Enabled;
        target.QueryCache.MaxEntries = QueryCacheMaxEntries ?? target.QueryCache.MaxEntries;
    }
}
