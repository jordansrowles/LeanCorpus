using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Store;
using System.Collections.Concurrent;
namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Holds a snapshot of segment readers and executes queries across all segments.
/// </summary>
public sealed partial class IndexSearcher : IDisposable
{
    private readonly MMapDirectory _directory;
    private readonly List<SegmentReader> _readers = [];
    private readonly BoundedLruCache<string, SegmentReaderState> _segmentReaderCache;
    private FileSnapshotLease? _snapshotLease;
    private readonly int[] _docBases;
    private readonly int _totalDocCount;
    private IndexStats? _stats;
    private readonly Lock _statsLock = new();
    private readonly AsyncLocal<FuzzyQueryExecutionContext?> _fuzzyQueryExecutionContext = new();
    private readonly ISimilarity _similarity;
    private readonly IndexSearcherConfig _config;
    private readonly bool _useLmScoring;
    private readonly bool _useBm25Scoring;
    [ThreadStatic] private static IndexSearcher? t_similaritySearcher;
    [ThreadStatic] private static string? t_similarityField;
    [ThreadStatic] private static ISimilarity? t_fieldSimilarity;
    private static readonly Dictionary<(string Field, string Term), int> EmptyGlobalDFs = new();
    private const string CombinedFieldsDocFreqKey = "\u0001combined-fields";
    private readonly QueryCache? _queryCache;

    // Marks this searcher's results in a cache that it shares with the searchers before and after it.
    private readonly long _queryCacheId = Interlocked.Increment(ref s_lastQueryCacheId);
    private static long s_lastQueryCacheId;
    private int _commitGeneration;
    private const int CollectionFrequencyCacheMaximumEntries = 1024;
    private const int CollectionFrequencyCacheMaximumTermLength = 512;
    private readonly BoundedGenerationCache<string, long> _collectionFrequencyCache = new(CollectionFrequencyCacheMaximumEntries);
    private ConcurrentDictionary<MltCacheKey, (string Field, string Term, float Score)[]>? _mltCache;
    private int _mltCacheCount;
    private const int MltCacheSoftCap = 64;
    private const int MltDocFreqCacheMaximumEntries = 1024;
    private const int MltDocFreqCacheMaximumTermLength = 512;
    private readonly BoundedGenerationCache<string, int> _mltDocFreqCache = new(MltDocFreqCacheMaximumEntries);

    private FuzzyQueryExecutionContext? CurrentFuzzyQueryExecutionContext
        => _fuzzyQueryExecutionContext.Value;

    private MultiTermExpansionContext? CurrentMultiTermExpansionContext
        => _fuzzyQueryExecutionContext.Value?.Expansions;

    /// <summary>Starts one search's shared fuzzy plans and multi-term expansions; disposal restores the outer search's.</summary>
    private IDisposable PushFuzzyQueryExecutionContext()
        => EnterFuzzyQueryExecutionContext(CreateFuzzyQueryExecutionContext());

    private FuzzyQueryExecutionContext CreateFuzzyQueryExecutionContext()
        => new(_readers, _config.UseFuzzyExpansionCache, _seededVectorPlans.Value);

    /// <summary>
    /// Makes <paramref name="context"/> current until disposal. An asynchronous iterator re-enters
    /// the same context on each step, because an AsyncLocal value set in one step does not survive
    /// into the next.
    /// </summary>
    private IDisposable EnterFuzzyQueryExecutionContext(FuzzyQueryExecutionContext context)
    {
        var previous = _fuzzyQueryExecutionContext.Value;
        _fuzzyQueryExecutionContext.Value = context;
        return new FuzzyQueryExecutionContextScope(this, previous);
    }

    private sealed class FuzzyQueryExecutionContextScope(
        IndexSearcher searcher,
        FuzzyQueryExecutionContext? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                searcher._fuzzyQueryExecutionContext.Value = previous;
            }
        }
    }

    /// <summary>Returns this search's recorded expansion for <paramref name="query"/> in <paramref name="reader"/>, if any.</summary>
    private bool TryGetSharedExpansion(Query query, SegmentReader reader, out IReadOnlyList<(string Term, long Offset)> terms)
    {
        if (CurrentMultiTermExpansionContext is { } context)
            return context.TryGet(query, reader, out terms);
        terms = [];
        return false;
    }

    private int ResolvedSearchConcurrency => _config.MaxConcurrency > 0
        ? _config.MaxConcurrency
        : Math.Max(1, Environment.ProcessorCount);

    private bool CanSearchSegmentsInParallel()
        => !OperatingSystem.IsBrowser() && _readers.Count > 1 && _config.ParallelSearch && ResolvedSearchConcurrency > 1;

    /// <summary>
    /// Identifies one MoreLikeThis term extraction: the source document, its fields in order, every
    /// frequency limit and the word length. <c>BoostByScore</c> applies after lookup and is not part
    /// of it. The key is per searcher, so entries never cross generations.
    /// </summary>
    private readonly record struct MltCacheKey(
        int DocId, string Fields, int MaxQueryTerms, int MinTermFreq, int MinDocFreq, int MaxDocFreq, int MinWordLength);

    private static IndexSearcherConfig CreateConfig(ISimilarity? similarity)
    {
        var config = new IndexSearcherConfig();
        if (similarity is not null)
            config.Similarity = similarity;
        return config;
    }

    /// <summary>Corpus-wide statistics computed at construction.</summary>
    public IndexStats Stats
    {
        get
        {
            if (_stats is { } stats)
                return stats;
            lock (_statsLock)
                return _stats ??= ComputeStats();
        }
    }

    /// <summary>The query result cache, or null if caching is disabled.</summary>
    public QueryCache? Cache => _queryCache;

    /// <summary>Gets entry and eviction metrics for this searcher's collection-frequency cache.</summary>
    public Diagnostics.CacheMetricsSnapshot CollectionFrequencyCacheMetrics => _collectionFrequencyCache.Metrics;

    /// <summary>Gets retained-resource estimates for this searcher's heavy segment-reader cache.</summary>
    public Diagnostics.SegmentReaderCacheMetricsSnapshot SegmentReaderCacheMetrics
    {
        get
        {
            SegmentReaderCacheResourceMetrics metrics = _segmentReaderCache.Metrics;
            SegmentReaderCacheResourceUsage resources = metrics.Resources;
            long liveDocsBytes = _readers.Sum(static reader => reader.LoadedLiveDocsBytes);
            return new Diagnostics.SegmentReaderCacheMetricsSnapshot
            {
                EntryCount = metrics.EntryCount,
                EvictionCount = metrics.EvictionCount,
                RetainedBytes = metrics.RetainedBytes + liveDocsBytes,
                MaximumRetainedBytes = metrics.MaximumRetainedBytes,
                PostingsAndTermsBytes = resources.PostingsAndTermsBytes,
                NormsAndLengthsBytes = resources.NormsAndLengthsBytes,
                StoredFieldsBytes = resources.StoredFieldsBytes,
                TermVectorsBytes = resources.TermVectorsBytes,
                DocValuesBytes = resources.DocValuesBytes,
                NumericIndexesBytes = resources.NumericIndexesBytes,
                SpatialIndexesBytes = resources.SpatialIndexesBytes,
                VectorsBytes = resources.VectorsBytes,
                LiveDocsAndParentsBytes = resources.LiveDocsAndParentsBytes + liveDocsBytes,
                OtherBytes = resources.OtherBytes,
                MappedVectorBytes = resources.MappedVectorBytes,
                MappedFileBytes = resources.MappedFileBytes,
            };
        }
    }

    /// <summary>The committed generation represented by this immutable searcher snapshot.</summary>
    public int CommitGeneration => _commitGeneration;

    internal long SnapshotRetainedBytes => _snapshotLease?.RetainedBytes ?? 0;
    internal string[] SnapshotRetainedFiles => _snapshotLease?.RetainedFiles ?? [];
    internal string[] SnapshotPendingDeletionFiles => _snapshotLease?.PendingDeletionFiles ?? [];

    /// <summary>Computes scoring factors for a term, dispatching to LM or classic path.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (float F1, float F2, float F3) ComputeTermFactors(
        int docFreq, float avgDocLength, long collectionFreq, string field)
    {
        if (_config.PerFieldSimilarities is null)
        {
            long globalTotalTerms = _useLmScoring ? Stats.GetFieldLengthSum(field) : 0;
            return _similarity.PrecomputeLmFactors(
                _totalDocCount,
                docFreq,
                avgDocLength,
                collectionFreq,
                globalTotalTerms);
        }

        var similarity = GetSimilarity(field);
        long totalTerms = similarity.RequiresCollectionStatistics
            ? Stats.GetFieldLengthSum(field)
            : 0;
        return similarity.PrecomputeLmFactors(
            _totalDocCount, docFreq, avgDocLength, collectionFreq, totalTerms);
    }

    /// <summary>Scores a term via the unified language-model path.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float ScoreTerm(
        float f1,
        float f2,
        float f3,
        float tf,
        int docLength,
        string field)
    {
        if (_config.PerFieldSimilarities is null)
        {
            return _useBm25Scoring
                ? Bm25Scorer.ScorePrecomputed(f1, f2, tf, docLength)
                : _similarity.ScoreLmPrecomputed(f1, f2, f3, tf, docLength);
        }

        var similarity = GetSimilarity(field);
        return similarity is Bm25Similarity
            ? Bm25Scorer.ScorePrecomputed(f1, f2, tf, docLength)
            : similarity.ScoreLmPrecomputed(f1, f2, f3, tf, docLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ISimilarity GetSimilarity(string field)
    {
        if (ReferenceEquals(t_similaritySearcher, this)
            && string.Equals(t_similarityField, field, StringComparison.Ordinal))
        {
            return t_fieldSimilarity!;
        }

        var similarity = _config.PerFieldSimilarities is not null
            && _config.PerFieldSimilarities.TryGetValue(field, out var fieldSimilarity)
                ? fieldSimilarity
                : _similarity;
        t_similaritySearcher = this;
        t_similarityField = field;
        t_fieldSimilarity = similarity;
        return similarity;
    }

    /// <summary>The metrics collector for this searcher.</summary>
    public Diagnostics.IMetricsCollector Metrics => _config.Metrics;

    /// <summary>Exposes the underlying segment readers for advanced use (e.g., spelling suggestions).</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal IReadOnlyList<SegmentReader> GetSegmentReaders() => _readers;

    /// <summary>
    /// Builds an immutable global ordinal map for a sorted DocValues field across this
    /// searcher's segment snapshots.
    /// </summary>
    /// <param name="fieldName">The sorted or sorted-set DocValues field.</param>
    /// <param name="sortedSet">When true, reads the sorted-set term dictionary.</param>
    /// <returns>A map whose source indexes match the current segment order.</returns>
    public OrdinalMap GetOrdinalMap(string fieldName, bool sortedSet = false)
    {
        ArgumentNullException.ThrowIfNull(fieldName);
        var sourceTerms = new IReadOnlyList<string>[_readers.Count];
        for (int i = 0; i < _readers.Count; i++)
        {
            sourceTerms[i] = sortedSet
                ? _readers[i].GetSortedSetDocValueTermsView(fieldName) ?? Array.Empty<string>()
                : _readers[i].GetSortedDocValueTermsView(fieldName) ?? Array.Empty<string>();
        }
        return OrdinalMap.Build(sourceTerms);
    }

    internal int CachedSegmentReaderCount => _segmentReaderCache.Count;

    internal long LoadedSegmentReaderCount => _segmentReaderCache.LoadCount;

    /// <summary>Calculates the on-disk size of the index.</summary>
    public Diagnostics.IndexSizeReport GetIndexSize()
        => Diagnostics.IndexSizeCalculator.Calculate(_directory.DirectoryPath);

    /// <summary>
    /// Initialises a new <see cref="IndexSearcher"/> by loading the latest committed segments from the given directory.
    /// </summary>
    /// <param name="directory">The index directory to open.</param>
    /// <param name="similarity">The scoring model to use. Defaults to BM25 if null.</param>
    public IndexSearcher(MMapDirectory directory, ISimilarity? similarity = null)
        : this(directory, CreateConfig(similarity))
    {
    }

    /// <summary>
    /// Initialises a new <see cref="IndexSearcher"/> by loading the latest committed segments from the given directory.
    /// </summary>
    /// <param name="directory">The index directory to open.</param>
    /// <param name="config">Searcher configuration including similarity model, parallelism, and caching options.</param>
    public IndexSearcher(MMapDirectory directory, IndexSearcherConfig config)
        : this(directory, config, writerSimilarity: null)
    {
    }

    internal IndexSearcher(MMapDirectory directory, IndexSearcherConfig config, ISimilarity? writerSimilarity)
        : this(directory, config, writerSimilarity, validatedCommit: null)
    {
    }

    /// <param name="directory">The index directory to open.</param>
    /// <param name="config">Searcher configuration.</param>
    /// <param name="writerSimilarity">The scoring model of the writer sharing the index, if any.</param>
    /// <param name="validatedCommit">
    /// A commit the caller has just recovered, so its files are not validated a second time. When null, the
    /// searcher recovers the latest commit itself.
    /// </param>
    /// <param name="queryCache">
    /// The result cache to use when caching is enabled, so that its counters outlive this searcher. When null, the
    /// searcher creates its own.
    /// </param>
    /// <param name="previous">
    /// The searcher that this one replaces, with the same directory and configuration. Segments that did not change keep
    /// what it has loaded, also when documents were deleted from them.
    /// </param>
    internal IndexSearcher(
        MMapDirectory directory,
        IndexSearcherConfig config,
        ISimilarity? writerSimilarity,
        IndexRecovery.RecoveryResult? validatedCommit,
        QueryCache? queryCache = null,
        IndexSearcher? previous = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        CompressionCodecRegistry.MarkIndexOpened();
        _directory = directory;
        _config = config;
        _segmentReaderCache = new BoundedLruCache<string, SegmentReaderState>(
            config.MaxCachedSegmentReaders,
            StringComparer.Ordinal,
            maxRetainedBytes: config.MaxCachedSegmentReaderBytes,
            resourceUsageSelector: static state => state.GetRetainedResourceUsage());
        _similarity = config.ResolveSimilarity(writerSimilarity);
        _useLmScoring = _similarity.RequiresCollectionStatistics;
        _useBm25Scoring = _similarity is Bm25Similarity;

        IndexOpenGuard.EnsureNoBlockingMigration(directory, config.CompatibilityMode);

        var recovery = validatedCommit ?? LoadLatestCommitWithGeneration();
        var segmentIds = recovery?.SegmentIds ?? [];
        var segmentInfos = recovery?.SegmentInfos ?? [];
        int generation = recovery?.Generation ?? 0;
        _commitGeneration = generation;
        IndexOpenGuard.EnsureCanOpenSegments(directory, segmentIds, config.CompatibilityMode, forWriting: false, config.CodecCatalog);

        // Load segment readers with a retry loop to handle the narrow window where a
        // background merge has deleted segment files but the commit file still references
        // the old segments. Re-reading the commit picks up the merged generation.
        const int maxAttempts = 3;
        int attempt = 1;
        var previousReaders = previous?._readers.ToDictionary(static reader => reader.Info.SegmentId, StringComparer.Ordinal);
        while (true)
        {
            FileSnapshotLease? attemptSnapshot = null;
            try
            {
                _readers.Clear();
                var selectedGenerations = SelectedGenerations(
                    segmentInfos.Select(static info => (info.SegmentId, info.DelGeneration)));
                attemptSnapshot = directory.AcquireSnapshot(
                    name => SegmentFileSet.IsSnapshotFile(name, selectedGenerations, config.CodecCatalog), out _);
                foreach (var info in segmentInfos)
                    _readers.Add(SegmentReader.Open(
                        directory, info, _segmentReaderCache, config.CodecCatalog, previousReaders?.GetValueOrDefault(info.SegmentId)));
                _snapshotLease = attemptSnapshot;
                attemptSnapshot = null;
                break;
            }
            catch (FileNotFoundException) when (attempt < maxAttempts)
            {
                recovery = LoadLatestCommitWithGeneration();
                // A newer commit explains the missing file. Only one that stays missing counts against the attempts.
                if (recovery?.Generation > generation)
                    attempt = 1;
                else
                    Thread.Sleep(10 * attempt++);
                segmentIds = recovery?.SegmentIds ?? [];
                segmentInfos = recovery?.SegmentInfos ?? [];
                generation = recovery?.Generation ?? 0;
                _commitGeneration = generation;
                IndexOpenGuard.EnsureCanOpenSegments(directory, segmentIds, config.CompatibilityMode, forWriting: false, config.CodecCatalog);
            }
            finally
            {
                attemptSnapshot?.Dispose();
            }
        }

        OpenedCommit = recovery;
        try
        {
            if (previous is not null)
                KeepLoadedSegments(previous);
            _docBases = AssignDocBases();
            _totalDocCount = _docBases.Length > 0
                ? _docBases[^1] + _readers[^1].MaxDoc
                : 0;

            // Persisted statistics are cheap to load. Missing statistics remain lazy.
            var statsPath = IndexStats.GetStatsPath(directory.DirectoryPath, generation);
            _stats = IndexStats.TryLoadFrom(statsPath);

            if (config.EnableQueryCache)
                _queryCache = queryCache ?? new QueryCache(config.QueryCacheMaxEntries);
            StartFileCheck();
        }
        catch
        {
            _segmentReaderCache.Dispose();
            _snapshotLease?.Dispose();
            _snapshotLease = null;
            config.DisposeOwnedDiagnostics();
            throw;
        }
    }

    /// <summary>
    /// Initialises a new <see cref="IndexSearcher"/> over the given pre-built segment list (NRT or snapshot scenario).
    /// </summary>
    /// <param name="directory">The index directory containing segment files.</param>
    /// <param name="segments">The explicit list of segment infos to search.</param>
    /// <param name="similarity">The scoring model to use. Defaults to BM25 if null.</param>
    public IndexSearcher(MMapDirectory directory, IReadOnlyList<SegmentInfo> segments, ISimilarity? similarity = null)
        : this(directory, CaptureDescriptors(segments), CreateConfig(similarity))
    {
    }

    /// <summary>
    /// Initialises a new <see cref="IndexSearcher"/> over an immutable segment descriptor list.
    /// </summary>
    /// <param name="directory">The index directory containing segment files.</param>
    /// <param name="segments">The immutable segment descriptors to search.</param>
    /// <param name="similarity">The scoring model to use. Defaults to BM25 if null.</param>
    public IndexSearcher(MMapDirectory directory, IReadOnlyList<SegmentDescriptor> segments, ISimilarity? similarity = null)
        : this(directory, CaptureDescriptors(segments), CreateConfig(similarity))
    {
    }

    /// <summary>
    /// Initialises a new <see cref="IndexSearcher"/> over the given pre-built segment list with the specified configuration.
    /// </summary>
    /// <param name="directory">The index directory containing segment files.</param>
    /// <param name="segments">The explicit list of segment infos to search.</param>
    /// <param name="config">Searcher configuration including similarity model, parallelism, and caching options.</param>
    public IndexSearcher(MMapDirectory directory, IReadOnlyList<SegmentInfo> segments, IndexSearcherConfig config)
        : this(directory, CaptureDescriptors(segments), config)
    {
    }

    /// <summary>
    /// Initialises a new <see cref="IndexSearcher"/> over an immutable segment descriptor list with the specified configuration.
    /// </summary>
    /// <param name="directory">The index directory containing segment files.</param>
    /// <param name="segments">The immutable segment descriptors to search.</param>
    /// <param name="config">Searcher configuration including similarity model, parallelism, and caching options.</param>
    public IndexSearcher(MMapDirectory directory, IReadOnlyList<SegmentDescriptor> segments, IndexSearcherConfig config)
        : this(directory, CaptureDescriptors(segments), config)
    {
    }

    private IndexSearcher(
        MMapDirectory directory,
        SegmentDescriptor[] segments,
        IndexSearcherConfig config)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        CompressionCodecRegistry.MarkIndexOpened();
        _directory = directory;
        _config = config;
        _segmentReaderCache = new BoundedLruCache<string, SegmentReaderState>(
            config.MaxCachedSegmentReaders,
            StringComparer.Ordinal,
            maxRetainedBytes: config.MaxCachedSegmentReaderBytes,
            resourceUsageSelector: static state => state.GetRetainedResourceUsage());
        _similarity = config.Similarity;
        _useLmScoring = _similarity.RequiresCollectionStatistics;
        _useBm25Scoring = _similarity is Bm25Similarity;

        IndexOpenGuard.EnsureNoBlockingMigration(directory, config.CompatibilityMode);
        IndexOpenGuard.EnsureCanOpenSegments(
            directory,
            segments.Select(static segment => segment.SegmentId),
            config.CompatibilityMode,
            forWriting: false,
            config.CodecCatalog);
        try
        {
            var selectedGenerations = SelectedGenerations(
                segments.Select(static segment => (segment.SegmentId, segment.DelGeneration)));
            _snapshotLease = directory.AcquireSnapshot(
                name => SegmentFileSet.IsSnapshotFile(name, selectedGenerations, config.CodecCatalog), out _);
            foreach (var descriptor in segments)
                _readers.Add(new SegmentReader(
                    directory, descriptor, _segmentReaderCache, config.CodecCatalog));

            _docBases = AssignDocBases();
            _totalDocCount = _docBases.Length > 0
                ? _docBases[^1] + _readers[^1].MaxDoc
                : 0;
            _stats = null;

            if (config.EnableQueryCache)
                _queryCache = new QueryCache(config.QueryCacheMaxEntries);
        }
        catch
        {
            _segmentReaderCache.Dispose();
            _snapshotLease?.Dispose();
            _snapshotLease = null;
            config.DisposeOwnedDiagnostics();
            throw;
        }
    }

    /// <summary>
    /// Takes over what another searcher has loaded of the segments that both have. Each state closes its files when the
    /// last searcher lets go of it, and every searcher keeps its own lease on the files until then.
    /// </summary>
    private void KeepLoadedSegments(IndexSearcher previous)
    {
        var unchanged = _readers.Where(static reader => reader.SharesFilesWithPrevious)
            .Select(static reader => reader.Info.SegmentId).ToHashSet(StringComparer.Ordinal);
        if (unchanged.Count == 0)
            return;
        var shared = previous._segmentReaderCache.ShareLoaded(
            (segmentId, state) => unchanged.Contains(segmentId) && state.HasNoFailures && state.TryAddHolder());
        int added = 0;
        try
        {
            while (added < shared.Count)
            {
                var (segmentId, state) = shared[added++];
                _segmentReaderCache.Add(segmentId, state);
            }
        }
        finally
        {
            for (; added < shared.Count; added++)
                shared[added].Value.Dispose();
        }
    }

    private static SegmentDescriptor[] CaptureDescriptors(IReadOnlyList<SegmentInfo> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        return segments.Select(static info => new SegmentDescriptor(info)).ToArray();
    }

    private static SegmentDescriptor[] CaptureDescriptors(IReadOnlyList<SegmentDescriptor> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        return segments.ToArray();
    }

    // The snapshot leases each segment's files at its selected deletion generation only: superseded
    // generations can be pruned at any moment and are never read through this searcher.
    private static Dictionary<string, int?> SelectedGenerations(
        IEnumerable<(string SegmentId, int? DelGeneration)> segments)
    {
        var selected = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var (segmentId, delGeneration) in segments)
            selected[segmentId] = delGeneration;
        return selected;
    }

    private int[] AssignDocBases()
    {
        var bases = new int[_readers.Count];
        int docBase = 0;
        for (int i = 0; i < _readers.Count; i++)
        {
            bases[i] = docBase;
            _readers[i].DocBase = docBase;
            docBase += _readers[i].MaxDoc;
        }
        return bases;
    }

    /// <summary>The commit this searcher opened, or null for an empty directory or an explicit segment list.</summary>
    internal IndexRecovery.RecoveryResult? OpenedCommit { get; }

    private IndexRecovery.RecoveryResult? LoadLatestCommitWithGeneration()
    {
        return IndexRecovery.RecoverForSearch(_directory.DirectoryPath, _config.CodecCatalog, _config.FileCheckMode);
    }

    private FileContentChecker? _fileChecker;

    /// <summary>The background check of this searcher's files, or null when there is none.</summary>
    internal FileContentChecker? FileChecker => _fileChecker;

    private void StartFileCheck()
    {
        if (_config.FileCheckMode != FileCheckMode.Background || _readers.Count == 0)
            return;

        _fileChecker = new FileContentChecker(
            _directory,
            _readers.Select(static reader => reader.Descriptor).ToArray(),
            _config.CodecCatalog,
            _config.FileCheckMegabytesPerSecond * 1_000_000L,
            OnFileDamaged);
        _fileChecker.Start();
    }

    private void OnFileDamaged(DamagedFile file, bool firstFound)
    {
        if (_config.DamagedFilePolicy == DamagedFilePolicy.FailSearches)
        {
            foreach (var reader in _readers)
            {
                if (reader.Descriptor.SegmentId.Equals(file.SegmentId, StringComparison.Ordinal))
                    reader.FailReads($"index file '{file.FileName}' is damaged: {file.Reason}");
            }
        }

        if (!firstFound)
            return;

        Diagnostics.LeanCorpusActivitySource.TraceFileDamaged(file);
        try { _config.FileDamaged?.Invoke(file); }
        catch (Exception exception) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "damaged file callback"); }
    }

    private List<string> LoadLatestCommit()
    {
        var recovery = LoadLatestCommitWithGeneration();
        return recovery?.SegmentIds ?? [];
    }

    /// <summary>Disposes all underlying segment readers.</summary>
    public void Dispose()
    {
        List<Exception>? failures = null;

        // The check reads files that the snapshot lease below keeps on disk.
        _fileChecker?.Dispose();
        foreach (var reader in _readers)
        {
            try { reader.Dispose(); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }

        try { _segmentReaderCache.Dispose(); }
        catch (Exception exception) { (failures ??= []).Add(exception); }

        var snapshotLease = _snapshotLease;
        _snapshotLease = null;
        if (snapshotLease is not null)
        {
            try { snapshotLease.Dispose(); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }

        try { _config.DisposeOwnedDiagnostics(); }
        catch (Exception exception) { (failures ??= []).Add(exception); }

        if (failures is not null)
            throw new AggregateException("Index searcher cleanup failed.", failures);
    }

    internal static Query RewriteQuery(Query query)
    {
        const int maxRewriteRounds = 16;
        for (int i = 0; i < maxRewriteRounds; i++)
        {
            var rewritten = query.Rewrite()
                ?? throw new InvalidOperationException("Query.Rewrite() returned null.");
            if (ReferenceEquals(rewritten, query))
                return query;
            query = rewritten;
        }

        throw new InvalidOperationException(
            $"Query rewrite did not stabilise after {maxRewriteRounds} rounds.");
    }
}
