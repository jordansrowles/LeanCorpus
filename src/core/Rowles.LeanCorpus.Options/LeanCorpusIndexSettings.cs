using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Configuration;

/// <summary>Bindable <see cref="IndexWriterConfig"/> settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusIndexWriterSettings
{
    /// <summary>Gets or sets <see cref="IndexWriterConfig.RamBufferSizeMB"/>.</summary>
    public double? RamBufferSizeMB { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.RamPerThreadHardLimitMB"/>.</summary>
    public double? RamPerThreadHardLimitMB { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.IndexingConcurrency"/>.</summary>
    public int? IndexingConcurrency { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MaxConcurrentFlushes"/>.</summary>
    public int? MaxConcurrentFlushes { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MaxBufferedDocs"/>.</summary>
    public int? MaxBufferedDocs { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MaxQueuedDocs"/>.</summary>
    public int? MaxQueuedDocs { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MaxQueuedBytes"/>.</summary>
    public long? MaxQueuedBytes { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.StorePayloads"/>.</summary>
    public bool? StorePayloads { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.StoreTermVectors"/>.</summary>
    public bool? StoreTermVectors { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.UseCompoundFile"/>.</summary>
    public bool? UseCompoundFile { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.DurableCommits"/>.</summary>
    public bool? DurableCommits { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.CompressionPolicy"/>.</summary>
    public FieldCompressionPolicy? CompressionPolicy { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.StoredFieldBlockSize"/>.</summary>
    public int? StoredFieldBlockSize { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.PostingsSkipInterval"/>.</summary>
    public int? PostingsSkipInterval { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.BKDMaxLeafSize"/>.</summary>
    public int? BKDMaxLeafSize { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.AnalyserInternCacheSize"/>.</summary>
    public int? AnalyserInternCacheSize { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MaxTokensPerDocument"/>.</summary>
    public int? MaxTokensPerDocument { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.TokenBudgetPolicy"/>.</summary>
    public TokenBudgetPolicy? TokenBudgetPolicy { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MergeThreshold"/>.</summary>
    public int? MergeThreshold { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MergeThrottleSegments"/>.</summary>
    public int? MergeThrottleSegments { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MaxConcurrentMerges"/>.</summary>
    public int? MaxConcurrentMerges { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.MaxPendingMergeBytes"/>.</summary>
    public long? MaxPendingMergeBytes { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.NormaliseVectors"/>.</summary>
    public bool? NormaliseVectors { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.VectorQuantisation"/>.</summary>
    public VectorQuantisation? VectorQuantisation { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.BuildHnswOnFlush"/>.</summary>
    public bool? BuildHnswOnFlush { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.HnswSeed"/>.</summary>
    public long? HnswSeed { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.TrackSequenceNumbers"/>.</summary>
    public bool? TrackSequenceNumbers { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.SoftDeletesEnabled"/>.</summary>
    public bool? SoftDeletesEnabled { get; set; }

    /// <summary>Gets or sets <see cref="IndexWriterConfig.SoftDeleteRetentionSeconds"/>.</summary>
    public double? SoftDeleteRetentionSeconds { get; set; }

    /// <summary>Gets or sets the HNSW graph build settings.</summary>
    public LeanCorpusHnswBuildSettings Hnsw { get; set; } = new();

    internal void Apply(IndexWriterDefaultOptions target)
    {
        target.RamBufferSizeMB = RamBufferSizeMB ?? target.RamBufferSizeMB;
        target.RamPerThreadHardLimitMB = RamPerThreadHardLimitMB ?? target.RamPerThreadHardLimitMB;
        target.IndexingConcurrency = IndexingConcurrency ?? target.IndexingConcurrency;
        target.MaxConcurrentFlushes = MaxConcurrentFlushes ?? target.MaxConcurrentFlushes;
        target.MaxBufferedDocs = MaxBufferedDocs ?? target.MaxBufferedDocs;
        target.MaxQueuedDocs = MaxQueuedDocs ?? target.MaxQueuedDocs;
        target.MaxQueuedBytes = MaxQueuedBytes ?? target.MaxQueuedBytes;
        target.StorePayloads = StorePayloads ?? target.StorePayloads;
        target.StoreTermVectors = StoreTermVectors ?? target.StoreTermVectors;
        target.UseCompoundFile = UseCompoundFile ?? target.UseCompoundFile;
        target.DurableCommits = DurableCommits ?? target.DurableCommits;
        target.CompressionPolicy = CompressionPolicy ?? target.CompressionPolicy;
        target.StoredFieldBlockSize = StoredFieldBlockSize ?? target.StoredFieldBlockSize;
        target.PostingsSkipInterval = PostingsSkipInterval ?? target.PostingsSkipInterval;
        target.BKDMaxLeafSize = BKDMaxLeafSize ?? target.BKDMaxLeafSize;
        target.AnalyserInternCacheSize = AnalyserInternCacheSize ?? target.AnalyserInternCacheSize;
        target.MaxTokensPerDocument = MaxTokensPerDocument ?? target.MaxTokensPerDocument;
        target.TokenBudgetPolicy = TokenBudgetPolicy ?? target.TokenBudgetPolicy;
        target.MergeThreshold = MergeThreshold ?? target.MergeThreshold;
        target.MergeThrottleSegments = MergeThrottleSegments ?? target.MergeThrottleSegments;
        target.MaxConcurrentMerges = MaxConcurrentMerges ?? target.MaxConcurrentMerges;
        target.MaxPendingMergeBytes = MaxPendingMergeBytes ?? target.MaxPendingMergeBytes;
        target.NormaliseVectors = NormaliseVectors ?? target.NormaliseVectors;
        target.VectorQuantisation = VectorQuantisation ?? target.VectorQuantisation;
        target.BuildHnswOnFlush = BuildHnswOnFlush ?? target.BuildHnswOnFlush;
        target.HnswSeed = HnswSeed ?? target.HnswSeed;
        target.TrackSequenceNumbers = TrackSequenceNumbers ?? target.TrackSequenceNumbers;
        target.SoftDeletesEnabled = SoftDeletesEnabled ?? target.SoftDeletesEnabled;
        target.SoftDeleteRetentionSeconds = SoftDeleteRetentionSeconds ?? target.SoftDeleteRetentionSeconds;
        target.Hnsw.M = Hnsw.M ?? target.Hnsw.M;
        target.Hnsw.EfConstruction = Hnsw.EfConstruction ?? target.Hnsw.EfConstruction;
        target.Hnsw.M0 = Hnsw.M0 ?? target.Hnsw.M0;
    }
}

/// <summary>Bindable HNSW graph build settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusHnswBuildSettings
{
    /// <summary>Gets or sets the number of neighbours per node on upper layers.</summary>
    public int? M { get; set; }

    /// <summary>Gets or sets the candidate list size while building.</summary>
    public int? EfConstruction { get; set; }

    /// <summary>Gets or sets the number of neighbours per node on the base layer.</summary>
    public int? M0 { get; set; }
}

/// <summary>Bindable <see cref="IndexSearcherConfig"/> settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusIndexSearcherSettings
{
    /// <summary>Gets or sets <see cref="IndexSearcherConfig.ParallelSearch"/>.</summary>
    public bool? ParallelSearch { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.MaxConcurrency"/>.</summary>
    public int? MaxConcurrency { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.EnableBlockMaxWand"/>.</summary>
    public bool? EnableBlockMaxWand { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.MaxCachedSegmentReaders"/>.</summary>
    public int? MaxCachedSegmentReaders { get; set; }

    /// <summary>Gets or sets <see cref="IndexSearcherConfig.MaxCachedSegmentReaderBytes"/>.</summary>
    public long? MaxCachedSegmentReaderBytes { get; set; }

    /// <summary>Gets or sets whether the query cache is enabled.</summary>
    public bool? EnableQueryCache { get; set; }

    /// <summary>Gets or sets the query cache capacity.</summary>
    public int? QueryCacheMaxEntries { get; set; }

    internal void Apply(IndexSearcherDefaultOptions target)
    {
        target.ParallelSearch = ParallelSearch ?? target.ParallelSearch;
        target.MaxConcurrency = MaxConcurrency ?? target.MaxConcurrency;
        target.EnableBlockMaxWand = EnableBlockMaxWand ?? target.EnableBlockMaxWand;
        target.MaxCachedSegmentReaders = MaxCachedSegmentReaders ?? target.MaxCachedSegmentReaders;
        target.MaxCachedSegmentReaderBytes = MaxCachedSegmentReaderBytes ?? target.MaxCachedSegmentReaderBytes;
        target.QueryCache.Enabled = EnableQueryCache ?? target.QueryCache.Enabled;
        target.QueryCache.MaxEntries = QueryCacheMaxEntries ?? target.QueryCache.MaxEntries;
    }
}

/// <summary>Bindable <see cref="SearcherManagerConfig"/> settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusSearcherManagerSettings
{
    /// <summary>Gets or sets <see cref="SearcherManagerConfig.RefreshInterval"/>, for example <c>00:00:02</c>.</summary>
    public TimeSpan? RefreshInterval { get; set; }
}

/// <summary>Bindable per-query defaults. Unset values keep the baseline.</summary>
public sealed class LeanCorpusSearchSettings
{
    /// <summary>Gets or sets the default limit on bytes a search may return.</summary>
    public long? MaxResultBytes { get; set; }

    /// <summary>Gets or sets the HNSW query defaults.</summary>
    public LeanCorpusHnswSearchSettings Hnsw { get; set; } = new();

    internal void Apply(SearchDefaultOptions target)
    {
        target.MaxResultBytes = MaxResultBytes ?? target.MaxResultBytes;
        target.Hnsw.Ef = Hnsw.Ef ?? target.Hnsw.Ef;
        target.Hnsw.MaxPostFilterRetries = Hnsw.MaxPostFilterRetries ?? target.Hnsw.MaxPostFilterRetries;
    }
}

/// <summary>Bindable HNSW query defaults. Unset values keep the baseline.</summary>
public sealed class LeanCorpusHnswSearchSettings
{
    /// <summary>Gets or sets the candidate list size while searching.</summary>
    public int? Ef { get; set; }

    /// <summary>Gets or sets how many times a filtered vector search widens its candidates.</summary>
    public int? MaxPostFilterRetries { get; set; }
}

/// <summary>Bindable JSON document mapping settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusJsonMappingSettings
{
    /// <summary>Gets or sets the separator between nested JSON property names in field names.</summary>
    public string? FieldNameSeparator { get; set; }

    /// <summary>Gets or sets the maximum JSON nesting depth.</summary>
    public int? MaxDepth { get; set; }

    /// <summary>Gets or sets the maximum length of a string indexed as a keyword field.</summary>
    public int? StringFieldMaxLength { get; set; }

    internal void Apply(JsonMappingDefaultOptions target)
    {
        target.FieldNameSeparator = FieldNameSeparator ?? target.FieldNameSeparator;
        target.MaxDepth = MaxDepth ?? target.MaxDepth;
        target.StringFieldMaxLength = StringFieldMaxLength ?? target.StringFieldMaxLength;
    }
}
