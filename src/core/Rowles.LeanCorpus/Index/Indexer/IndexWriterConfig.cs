using Rowles.LeanCorpus.Annotations;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.CodecKit;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Configuration for the IndexWriter. Browser WebAssembly selects volatile commits,
/// smaller buffers and serial execution. Unsupported durability/concurrency settings
/// are rejected before writer ownership is acquired.
/// </summary>
public sealed class IndexWriterConfig
{
    /// <summary>The built-in desktop default for durable commits. Browser defaults are volatile.</summary>
    public const bool BuiltInDurableCommits = true;

    /// <summary>
    /// Initialises a new configuration and snapshots the current process-wide defaults.
    /// </summary>
    public IndexWriterConfig()
        : this(LeanCorpusDefaults.GetSnapshot(), applyFactories: true)
    {
    }

    internal IndexWriterConfig(LeanCorpusDefaultSnapshot snapshot, bool applyFactories)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        CodecCatalog = Effective(snapshot.Codecs.Catalog, CodecCatalog.Default);
        CompatibilityMode = Effective(snapshot.IndexOpen.CompatibilityMode, IndexOpenCompatibilityMode.Strict);

        var defaults = snapshot.IndexWriter;
        RamBufferSizeMB = Effective(defaults.RamBufferSizeMB, RamBufferSizeMB);
        RamPerThreadHardLimitMB = Effective(defaults.RamPerThreadHardLimitMB, RamPerThreadHardLimitMB);
        IndexingConcurrency = Effective(defaults.IndexingConcurrency, IndexingConcurrency);
        MaxConcurrentFlushes = Effective(defaults.MaxConcurrentFlushes, MaxConcurrentFlushes);
        MaxBufferedDocs = Effective(defaults.MaxBufferedDocs, MaxBufferedDocs);
        MaxQueuedDocs = Effective(defaults.MaxQueuedDocs, MaxQueuedDocs);
        MaxQueuedBytes = Effective(defaults.MaxQueuedBytes, MaxQueuedBytes);
        StorePayloads = Effective(defaults.StorePayloads, StorePayloads);
        StoreTermVectors = Effective(defaults.StoreTermVectors, StoreTermVectors);
        UseCompoundFile = Effective(defaults.UseCompoundFile, UseCompoundFile);
        DurableCommits = Effective(defaults.DurableCommits, !OperatingSystem.IsBrowser() && BuiltInDurableCommits);
        CompressionPolicy = Effective(defaults.CompressionPolicy, FieldCompressionPolicy.Deflate);
        StoredFieldBlockSize = Effective(defaults.StoredFieldBlockSize, StoredFieldBlockSize);
#pragma warning disable CS0618 // The ignored postings skip interval stays accepted until 5.0.
        PostingsSkipInterval = Effective(defaults.PostingsSkipInterval, PostingsSkipInterval);
#pragma warning restore CS0618
        BKDMaxLeafSize = Effective(defaults.BKDMaxLeafSize, BKDMaxLeafSize);
#pragma warning disable CS0618 // The ignored analyser cache size stays accepted until 5.0.
        AnalyserInternCacheSize = Effective(defaults.AnalyserInternCacheSize, AnalyserInternCacheSize);
#pragma warning restore CS0618
        MaxTokensPerDocument = Effective(defaults.MaxTokensPerDocument, MaxTokensPerDocument);
        TokenBudgetPolicy = Effective(defaults.TokenBudgetPolicy, TokenBudgetPolicy.Truncate);
        RepeatedValuePositionGap = Effective(defaults.RepeatedValuePositionGap, RepeatedValuePositionGap);
        MergeThreshold = Effective(defaults.MergeThreshold, MergeThreshold);
        MergeThrottleSegments = Effective(defaults.MergeThrottleSegments, MergeThrottleSegments);
        MaxConcurrentMerges = Effective(defaults.MaxConcurrentMerges, MaxConcurrentMerges);
        MaxPendingMergeBytes = Effective(defaults.MaxPendingMergeBytes, MaxPendingMergeBytes);
        NormaliseVectors = Effective(defaults.NormaliseVectors, NormaliseVectors);
        VectorQuantisation = Effective(defaults.VectorQuantisation, VectorQuantisation.None);
        BuildHnswOnFlush = Effective(defaults.BuildHnswOnFlush, BuildHnswOnFlush);
        if (defaults.HnswSeed.IsSet)
            HnswSeed = defaults.HnswSeed.Value;
#pragma warning disable CS0618 // Deprecated sequence ranges stay supported until 5.0 (ADR061).
        TrackSequenceNumbers = Effective(defaults.TrackSequenceNumbers, TrackSequenceNumbers);
#pragma warning restore CS0618
        SoftDeletesEnabled = Effective(defaults.SoftDeletesEnabled, SoftDeletesEnabled);
        SoftDeleteRetentionSeconds = Effective(defaults.SoftDeleteRetentionSeconds, SoftDeleteRetentionSeconds);

        var hnsw = defaults.Hnsw;
        HnswBuildConfig = new Codecs.Hnsw.HnswBuildConfig
        {
            M = Effective(hnsw.M, HnswBuildConfig.M),
            EfConstruction = Effective(hnsw.EfConstruction, HnswBuildConfig.EfConstruction),
            M0 = Effective(hnsw.M0, HnswBuildConfig.M0),
        };

        if (!applyFactories)
            return;

        var analysis = defaults.Analysis;
        if (analysis.DefaultAnalyserFactory.IsSet)
            DefaultAnalyser = Require(analysis.DefaultAnalyserFactory.Value(), nameof(analysis.DefaultAnalyserFactory));
        if (analysis.FieldAnalyserFactories.Count > 0)
        {
            FieldAnalysers = new Dictionary<string, IAnalyser>(analysis.FieldAnalyserFactories.Count, StringComparer.Ordinal);
            foreach (var pair in analysis.FieldAnalyserFactories)
                FieldAnalysers.Add(pair.Key, Require(pair.Value(), $"{nameof(analysis.FieldAnalyserFactories)}[{pair.Key}]"));
        }
        if (analysis.StopWords.IsSet)
            StopWords = analysis.StopWords.Value.ToArray();
        if (analysis.CharFilterFactories.Count > 0)
        {
            var charFilters = new ICharFilter[analysis.CharFilterFactories.Count];
            for (int i = 0; i < charFilters.Length; i++)
                charFilters[i] = Require(analysis.CharFilterFactories[i](), $"{nameof(analysis.CharFilterFactories)}[{i}]");
            CharFilters = charFilters;
        }

        if (defaults.DeletionPolicyFactory.IsSet)
            DeletionPolicy = Require(defaults.DeletionPolicyFactory.Value(), nameof(defaults.DeletionPolicyFactory));
        if (defaults.MergePolicyFactory.IsSet)
            MergePolicy = Require(defaults.MergePolicyFactory.Value(), nameof(defaults.MergePolicyFactory));
        if (snapshot.Scoring.SimilarityFactory.IsSet)
            _similarity = Require(snapshot.Scoring.SimilarityFactory.Value(), nameof(snapshot.Scoring.SimilarityFactory));
        if (snapshot.Diagnostics.MetricsCollectorFactory.IsSet)
            Metrics = Require(snapshot.Diagnostics.MetricsCollectorFactory.Value(), nameof(snapshot.Diagnostics.MetricsCollectorFactory));
    }

    private static T Effective<T>(DefaultOverride<T> value, T builtIn)
        => value.IsSet ? value.Value : builtIn;

    private static T Require<T>(T? value, string name) where T : class
        => value ?? throw new InvalidOperationException($"The global default factory '{name}' returned null.");

    /// <summary>Gets or sets the immutable codec catalogue used when opening existing segments.</summary>
    public CodecCatalog CodecCatalog { get; set; } = CodecCatalog.Default;

    /// <summary>RAM buffer size in megabytes before an automatic flush. Default: 16 in a browser, 512 elsewhere.</summary>
    public double RamBufferSizeMB { get; set; } = OperatingSystem.IsBrowser() ? 16.0 : 512.0;

    /// <summary>
    /// Hard memory limit for one DWPT before it must be flushed. Default: 8 MiB in a browser, 256 MiB elsewhere. With
    /// zero or more than 1,945 MiB, a DWPT is flushed at 1,945 MiB, because its buffers cannot address more than 2 GiB.
    /// </summary>
    public double RamPerThreadHardLimitMB { get; set; } = OperatingSystem.IsBrowser() ? 8.0 : 256.0;

    /// <summary>
    /// Maximum number of producer workers and DWPTs. Zero selects the available processor
    /// count (one in a browser); positive values are used exactly as specified. Browser values above one are unsupported.
    /// </summary>
    public int IndexingConcurrency { get; set; } = OperatingSystem.IsBrowser() ? 1 : 0;

    /// <summary>Maximum number of segment flushes allowed to execute concurrently.</summary>
    public int MaxConcurrentFlushes { get; set; } = 1;

    /// <summary>Maximum number of buffered documents before an automatic flush. Default: 1,000 in a browser, 10,000 elsewhere.</summary>
    public int MaxBufferedDocs { get; set; } = OperatingSystem.IsBrowser() ? 1_000 : 10_000;

    /// <summary>
    /// Maximum number of documents admitted into DWPT buffers before producers apply backpressure.
    /// A full limit detaches the largest buffered DWPT as a flush snapshot to release admission slots;
    /// other producers wait rather than flushing their own buffers. It does not cap
    /// physical flushes already in progress. A positive value also sets the async command-channel
    /// capacity, counted in commands rather than documents; when the document limit is disabled, that
    /// channel uses its default capacity of 4096. A queued command references its caller's documents
    /// without copying them, and every asynchronous add waits for its own command to complete, so the
    /// documents waiting in the channel are bounded by the caller's in-flight adds, not by this limit.
    /// Ordered lists larger than this limit are admitted as sequential chunks of at most this size.
    /// Set to 0 to disable the document admission limit (not recommended).
    /// Default: 20,000.
    /// </summary>
    public int MaxQueuedDocs { get; set; } = OperatingSystem.IsBrowser() ? 2_000 : 20_000;

    /// <summary>
    /// Maximum estimated bytes of indexed data held in DWPT buffers and pending flush snapshots before a
    /// flush is triggered and producers wait for flush progress. The smaller of this and
    /// <see cref="RamBufferSizeMB"/> applies. Documents still waiting in the asynchronous command channel
    /// are not counted; see <see cref="MaxQueuedDocs"/>. Set to 0 to disable.
    /// </summary>
    public long MaxQueuedBytes { get; set; } = (OperatingSystem.IsBrowser() ? 16L : 512L) * 1024 * 1024;

    /// <summary>Default analyser used for fields without a specific mapping.</summary>
    public IAnalyser DefaultAnalyser { get; set; } = new StandardAnalyser();

    /// <summary>Per-field analyser overrides. Key is the field name.</summary>
    public Dictionary<string, IAnalyser> FieldAnalysers { get; set; } = new();

    /// <summary>
    /// Returns the analyser overrides of <see cref="Schema"/> and <see cref="FieldAnalysers"/>.
    /// An entry in <see cref="FieldAnalysers"/> wins when a field has both.
    /// </summary>
    internal Dictionary<string, IAnalyser> GetEffectiveFieldAnalysers()
    {
        var analysers = new Dictionary<string, IAnalyser>(FieldAnalysers.Count, StringComparer.Ordinal);
        if (Schema is { } schema)
        {
            foreach (var (field, mapping) in schema.Mappings)
            {
                if (mapping.Analyser is { } analyser)
                    analysers[field] = analyser;
            }
        }

        foreach (var (field, analyser) in FieldAnalysers)
            analysers[field] = analyser;
        return analysers;
    }

    /// <summary>
    /// Whether the writer records a changed analysis identity instead of refusing it. Default:
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>An index records the analysis identity of every analysed field (ADR051): the
    /// <see cref="IAnalysisIdentityProvider.AnalysisId"/> of its analyser, or
    /// <see cref="AnalysisIdentity.Unidentified"/> when the analyser declares none or writer-level
    /// <see cref="CharFilters"/> are configured. When a field's identity would change, or the index
    /// was written before identities were recorded, the writer throws
    /// <see cref="AnalysisIdentityMismatchException"/>: on open for a recorded field, or before a new
    /// field's first analysis.</para>
    /// <para>Set this only when mixing terms from two analyses is acceptable, for example after
    /// confirming that a field's output did not change for your content. Existing terms are not
    /// reanalysed. To change a field's analysis safely, reindex it from source into a new index.</para>
    /// </remarks>
    public bool AcceptAnalysisIdentityChanges { get; set; }

    /// <summary>Deletion policy applied after each commit. Default: keep latest only.</summary>
    public IIndexDeletionPolicy DeletionPolicy { get; set; } = new KeepLatestCommitPolicy();

    private ISimilarity _similarity = Bm25Similarity.Instance;

    /// <summary>
    /// Scoring model for searches made through the <see cref="LeanCorpusIndexHandle"/> that owns this writer,
    /// unless <see cref="IndexSearcherConfig.Similarity"/> is set too. Default: BM25. It does not
    /// change what is written, and a searcher created on its own cannot see it: set the model there instead.
    /// </summary>
    public ISimilarity Similarity
    {
        get => _similarity;
        set
        {
            _similarity = value;
            ChosenSimilarity = value;
        }
    }

    /// <summary>The scoring model set on this configuration, or null when it still has its default.</summary>
    internal ISimilarity? ChosenSimilarity { get; private set; }

    /// <summary>Whether to store per-position payloads in the postings.</summary>
    public bool StorePayloads { get; set; }

    /// <summary>Whether to store term vectors for text fields.</summary>
    public bool StoreTermVectors { get; set; }

    /// <summary>
    /// Whether to store immutable segment codec files in one memory-mapped <c>.cfs</c> file.
    /// Deletion and segment-statistics files remain separate so they can be replaced without
    /// rewriting the compound file. Defaults to <see langword="false"/> for compatibility.
    /// </summary>
    public bool UseCompoundFile { get; set; }

    /// <summary>
    /// When <c>true</c> (the desktop default), <see cref="IndexWriter.Commit"/> flushes file contents and
    /// directory metadata to disk via <c>fsync</c> before and after the <c>segments_N</c> rename,
    /// guaranteeing the commit survives a power loss. If the final directory fsync fails after
    /// the atomic rename, the commit may already be visible but its durability is unconfirmed;
    /// <see cref="IndexWriter.Commit"/> throws and the writer must be disposed and reopened.
    /// Browser storage is volatile: the browser default is false and true is unsupported.
    /// Elsewhere, disable only when durability is not required.
    /// </summary>
    public bool DurableCommits { get; set; }

    /// <summary>
    /// Test-only replacement for the directory sync performed after a prepared commit has
    /// been atomically published. When <see langword="null"/>, the platform directory sync is used.
    /// </summary>
    internal Action<string>? PreparedCommitPublicationSync { get; set; }

    /// <summary>
    /// Compatibility guardrail applied when opening an existing index. Defaults to strict mode.
    /// </summary>
    public IndexOpenCompatibilityMode CompatibilityMode { get; set; } = IndexOpenCompatibilityMode.Strict;

    /// <summary>
    /// Compression algorithm for stored fields. Default: Deflate.
    /// Options: None, Deflate, Brotli, and any registered optional codec.
    /// </summary>
    public FieldCompressionPolicy CompressionPolicy { get; set; } = FieldCompressionPolicy.Deflate;

    /// <summary>
    /// Maximum documents per stored field block. Blocks can be smaller when the
    /// 1 MiB raw-byte target is reached. Default: 16.
    /// </summary>
    public int StoredFieldBlockSize { get; set; } = 16;

    /// <summary>
    /// Has no effect. Postings are written in fixed blocks of 128 documents, each with its own skip data.
    /// </summary>
    [RemoveIn("5.0.0")]
    [Obsolete("Postings are written in fixed blocks of 128 documents, so this setting has no effect. It will be removed in 5.0.")]
    public int PostingsSkipInterval { get; set; } = 128;

    /// <summary>
    /// Segment count threshold that triggers a tiered merge. When the number of segments
    /// at a given size tier reaches this value, the smallest are merged. Default: 10.
    /// When <see cref="MergePolicy"/> is set to a non-default value, this property is ignored.
    /// </summary>
    public int MergeThreshold
    {
        get => _mergeThreshold;
        set
        {
            _mergeThreshold = value;
            if (!_mergePolicyExplicitlySet)
                _mergePolicy = new TieredMergePolicy(value);
        }
    }

    /// <summary>
    /// The merge policy used to select segments for merging. Defaults to
    /// <see cref="TieredMergePolicy"/> with the configured <see cref="MergeThreshold"/>.
    /// Set to <see cref="NoMergePolicy.Instance"/> to disable automatic merging.
    /// </summary>
    public IMergePolicy MergePolicy
    {
        get => _mergePolicy;
        set
        {
            _mergePolicy = value ?? throw new ArgumentNullException(nameof(value));
            _mergePolicyExplicitlySet = true;
        }
    }

    private int _mergeThreshold = 10;
    private IMergePolicy _mergePolicy = new TieredMergePolicy(10);
    private bool _mergePolicyExplicitlySet;

    /// <summary>
    /// Maximum number of point values in a BKD tree leaf node. Smaller leaves give faster
    /// range queries at the cost of larger index files. The shared setting requires at least
    /// two points for the established 1D writer; internal Packed BKD v1 can represent one.
    /// Default: 512.
    /// </summary>
    public int BKDMaxLeafSize { get; set; } = 512;

    /// <summary>
    /// Has no effect. The analyser passes tokens on without creating strings, so there is no cache to size.
    /// Default: 4096.
    /// </summary>
    [RemoveIn("5.0.0")]
    [Obsolete("The analyser creates no strings to cache, so this setting has no effect. It will be removed in 5.0.")]
    public int AnalyserInternCacheSize { get; set; } = 4096;

    /// <summary>
    /// Custom stop words for the default StandardAnalyser. When <see langword="null"/>,
    /// <see cref="Analysis.StopWords.English"/> (the classic 33-word English list) is used.
    /// Set to <see cref="Analysis.StopWords.EnglishExtended"/> for more aggressive filtering,
    /// or pass an empty list to disable stop word removal entirely.
    /// </summary>
    public IReadOnlyList<string>? StopWords { get; set; }

    /// <summary>
    /// Metrics collector for flush, merge, and commit latency tracking.
    /// Default: <see cref="Diagnostics.NullMetricsCollector"/> (no-op).
    /// </summary>
    public Diagnostics.IMetricsCollector Metrics { get; set; } = Diagnostics.NullMetricsCollector.Instance;

    /// <summary>
    /// How much Store evidence the writer keeps for <see cref="IndexWriter.CaptureStoreDiagnostics"/>.
    /// The default, <see cref="Diagnostics.StoreTraceLevel.Summary"/>, keeps only the last commit's
    /// diagnostics and adds no work to flushes, packs or merges. The other levels keep a bounded trace.
    /// </summary>
    public Diagnostics.StoreTraceLevel StoreTraceLevel { get; set; } = Diagnostics.StoreTraceLevel.Summary;

    /// <summary>
    /// Character-level filters applied to text before tokenisation.
    /// Run in order before the analyser. Their offset maps are composed so indexed UTF-16 token offsets refer
    /// to the original field value. Default: empty (no char filters).
    /// </summary>
    public IReadOnlyList<ICharFilter> CharFilters { get; set; } = [];

    /// <summary>
    /// Positions left free between two values of one text field in a document, from 0 to 10,000. Default: 100.
    /// A phrase only matches across two values when its slop is at least this, so 100 keeps ordinary phrases inside
    /// one value. Use 0 when the values are pieces of one text. Only affects documents indexed from now on.
    /// </summary>
    public int RepeatedValuePositionGap { get; set; } = 100;

    /// <summary>
    /// Maximum number of tokens allowed per text field per document.
    /// 0 means unlimited (no budget enforcement). Default: 0.
    /// </summary>
    public int MaxTokensPerDocument { get; set; }

    /// <summary>
    /// Action taken when a document exceeds <see cref="MaxTokensPerDocument"/>.
    /// Default: <see cref="TokenBudgetPolicy.Truncate"/>.
    /// </summary>
    public TokenBudgetPolicy TokenBudgetPolicy { get; set; } = TokenBudgetPolicy.Truncate;

    /// <summary>
    /// Optional schema defining per-field types and validation rules.
    /// When null (default), documents are accepted without schema validation.
    /// </summary>
    public IndexSchema? Schema { get; set; }

    /// <summary>
    /// Optional index-time sort order. When set, documents within each segment
    /// are physically reordered at flush time. Default: null (insertion order).
    /// </summary>
    public IndexSort? IndexSort { get; set; }

    /// <summary>
    /// Maximum number of unmerged segments before AddDocument schedules a background merge
    /// and blocks until it completes, however long that takes. Provides backpressure to prevent
    /// unbounded segment accumulation. AddDocument goes on without waiting when the merge policy
    /// finds nothing to merge, or while a commit is prepared. Default: 0 (disabled).
    /// </summary>
    public int MergeThrottleSegments { get; set; }

    /// <summary>Maximum number of background merges allowed to run concurrently.</summary>
    public int MaxConcurrentMerges { get; set; } = 1;

    /// <summary>Pending merge bytes that trigger producer backpressure. Zero disables the byte limit.</summary>
    public long MaxPendingMergeBytes { get; set; } = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Whether vector fields should be normalised (L2) at index time. When true, dot product
    /// equals cosine similarity, enabling cheaper search. Default: <c>true</c>.
    /// </summary>
    public bool NormaliseVectors { get; set; } = true;

    /// <summary>
    /// Quantisation strategy for vector fields. <see cref="Codecs.Vectors.VectorQuantisation.None"/> (default)
    /// stores raw float32 vectors. Historical <see cref="Codecs.Vectors.VectorQuantisation.Int8"/> and
    /// <see cref="Codecs.Vectors.VectorQuantisation.BBQ"/> files remain readable, but both write paths are
    /// retired. New vector indexes use Float32. Default: <see cref="Codecs.Vectors.VectorQuantisation.None"/>.
    /// </summary>
    public VectorQuantisation VectorQuantisation { get; set; } = VectorQuantisation.None;

    /// <summary>
    /// Builds a Float32 vector graph (<c>.vgr</c>) for every unquantised vector field with at least two
    /// vectors at flush time, and rebuilds it on every merge. Vector queries then traverse the graph
    /// and rescore candidates exactly, falling back to exact search for selective filters, an
    /// exhausted work budget or an unavailable graph. Building costs time at flush and on every
    /// merge, and roughly <c>(1 + M0) * 4</c> bytes per vector. Historical <c>.hnsw</c> graphs stay
    /// ignored. Default: <c>false</c>.
    /// </summary>
    public bool BuildHnswOnFlush { get; set; }

    /// <summary>Vector graph build parameters used when <see cref="BuildHnswOnFlush"/> is enabled.</summary>
    public Codecs.Hnsw.HnswBuildConfig HnswBuildConfig { get; set; } = new();

    /// <summary>
    /// Seed for vector graph insertion order and level assignment. The same seed, vectors and
    /// parameters produce a byte-identical graph. When null, a fixed default seed is used so builds
    /// stay reproducible. Default: <c>null</c>.
    /// </summary>
    public long? HnswSeed { get; set; }

    /// <summary>
    /// When <c>true</c>, detached flushes reserve monotonically-increasing sequence ranges
    /// and persist those ranges in segment metadata. These are flush-generation ranges,
    /// not a guarantee of strict concurrent document-admission order.
    /// Default: <c>false</c> (off for backward compatibility).
    /// </summary>
    [RemoveIn("5.0.0")]
    [Obsolete("Sequence ranges record flush order, not admission order, and nothing reads them. They will be removed in 5.0; see ADR061.")]
    public bool TrackSequenceNumbers { get; set; }

    /// <summary>
    /// When <c>true</c>, soft-deleted documents are retained on disk until
    /// <see cref="SoftDeleteRetentionSeconds"/> elapses. The soft-delete timestamp is written
    /// alongside the live-docs bitmap in the <c>.del</c> file. Default: <c>false</c>.
    /// </summary>
    public bool SoftDeletesEnabled { get; set; }

    /// <summary>
    /// Minimum number of seconds to retain soft-deleted documents before they are eligible
    /// for physical reclamation during a merge. Only used when <see cref="SoftDeletesEnabled"/>
    /// is <c>true</c>: a writer without soft deletes keeps every document that was soft-deleted earlier.
    /// Default: 86400 (24 hours).
    /// </summary>
    public double SoftDeleteRetentionSeconds { get; set; } = 86400.0;

    /// <summary>The retention that merges apply. Without soft deletes, none that exist may expire.</summary>
    internal double EffectiveSoftDeleteRetentionSeconds => SoftDeletesEnabled ? SoftDeleteRetentionSeconds : double.PositiveInfinity;

    /// <summary>
    /// Validates that property values are individually sensible and mutually consistent.
    /// Called by <see cref="IndexWriter"/> at construction time so that misconfiguration
    /// is surfaced before any state is set up.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when a property is invalid.</exception>
    public void Validate()
    {
        ValidatePlatform();
        if (BuildHnswOnFlush && HnswBuildConfig is null)
            throw new ArgumentException("HnswBuildConfig must not be null when BuildHnswOnFlush is enabled.", nameof(HnswBuildConfig));

        var vectorDecision = VectorCodecFiles.CanCreate(VectorQuantisation);
        if (!vectorDecision.IsAllowed)
            throw new ArgumentException($"{vectorDecision.ReasonCode}: {vectorDecision.Explanation}", nameof(VectorQuantisation));

        if (RamBufferSizeMB < 0)
            throw new ArgumentException("RamBufferSizeMB must not be negative.", nameof(RamBufferSizeMB));

        if (RamPerThreadHardLimitMB < 0)
            throw new ArgumentException("RamPerThreadHardLimitMB must not be negative.", nameof(RamPerThreadHardLimitMB));

        if (IndexingConcurrency < 0)
            throw new ArgumentException("IndexingConcurrency must not be negative.", nameof(IndexingConcurrency));

        if (MaxConcurrentFlushes < 1)
            throw new ArgumentException("MaxConcurrentFlushes must be at least 1.", nameof(MaxConcurrentFlushes));

        if (MaxBufferedDocs < 0)
            throw new ArgumentException("MaxBufferedDocs must not be negative.", nameof(MaxBufferedDocs));

        if (RamBufferSizeMB <= 0.0 && RamPerThreadHardLimitMB <= 0.0 && MaxBufferedDocs == 0)
            throw new ArgumentException(
                "At least one flush trigger must be configured.");

        if (MaxQueuedDocs < 0)
            throw new ArgumentException("MaxQueuedDocs must not be negative.", nameof(MaxQueuedDocs));

        if (MaxQueuedBytes < 0)
            throw new ArgumentException("MaxQueuedBytes must not be negative.", nameof(MaxQueuedBytes));

        StoredFieldsBlockPolicy.ValidateMaximumDocumentCount(
            StoredFieldBlockSize, nameof(StoredFieldBlockSize));

#pragma warning disable CS0618 // The ignored postings skip interval stays accepted until 5.0.
        if (PostingsSkipInterval < 1)
            throw new ArgumentException("PostingsSkipInterval must be at least 1.", nameof(PostingsSkipInterval));
#pragma warning restore CS0618

        if (BKDMaxLeafSize < 2)
            throw new ArgumentException("BKDMaxLeafSize must be at least 2.", nameof(BKDMaxLeafSize));

#pragma warning disable CS0618 // The ignored analyser cache size stays accepted until 5.0.
        if (AnalyserInternCacheSize < 0)
            throw new ArgumentException("AnalyserInternCacheSize must not be negative.", nameof(AnalyserInternCacheSize));
#pragma warning restore CS0618

        if (MaxTokensPerDocument < 0)
            throw new ArgumentException("MaxTokensPerDocument must not be negative.", nameof(MaxTokensPerDocument));

        if (RepeatedValuePositionGap is < 0 or > 10_000)
            throw new ArgumentException("RepeatedValuePositionGap must be between 0 and 10,000.", nameof(RepeatedValuePositionGap));

        if (MergeThrottleSegments < 0)
            throw new ArgumentException("MergeThrottleSegments must not be negative.", nameof(MergeThrottleSegments));

        if (MaxConcurrentMerges < 1)
            throw new ArgumentException("MaxConcurrentMerges must be at least 1.", nameof(MaxConcurrentMerges));

        if (MaxPendingMergeBytes < 0)
            throw new ArgumentException("MaxPendingMergeBytes must not be negative.", nameof(MaxPendingMergeBytes));

        if (MergeThreshold < 2)
            throw new ArgumentException("MergeThreshold must be at least 2.", nameof(MergeThreshold));

        if (SoftDeletesEnabled && !(SoftDeleteRetentionSeconds > 0))
            throw new ArgumentException(
                "SoftDeleteRetentionSeconds must be positive when SoftDeletesEnabled is true.",
                nameof(SoftDeleteRetentionSeconds));

        if (CodecCatalog is null)
            throw new ArgumentException("CodecCatalog must not be null.", nameof(CodecCatalog));

        if (!CodecCatalog.TryGetCompressionCodec((byte)CompressionPolicy, out _))
            throw new ArgumentException(
                $"No compression codec is registered for policy '{CompressionPolicy}'. " +
                "Add the matching codec to the writer's immutable CodecCatalog before opening the writer.",
                nameof(CompressionPolicy));
    }

    // Also checked at operation admission because configurations remain caller-owned and mutable.
    internal void ValidatePlatform()
    {
        if (!OperatingSystem.IsBrowser())
            return;
        if (DurableCommits)
            throw new PlatformNotSupportedException("Browser storage is volatile. DurableCommits must be false.");
        if (CompressionPolicy == FieldCompressionPolicy.Brotli)
            throw new PlatformNotSupportedException("Brotli stored-field compression is unsupported in browser WebAssembly. Use Deflate or None.");
        if (IndexingConcurrency > 1 || MaxConcurrentFlushes != 1 || MaxConcurrentMerges != 1)
            throw new PlatformNotSupportedException("Browser indexing, flushes and merges execute serially. Concurrency must be one (or zero for automatic indexing selection).");
    }
}
