using Rowles.LeanCorpus.Annotations;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment.Merging;
using Rowles.LeanCorpus.Index.Compatibility;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// Tiered merge policy. When the number of segments at a given size tier
/// exceeds a configurable threshold, the smallest segments in that tier
/// are merged into one. Old segments are removed only after the merged
/// segment is fully committed.
/// </summary>
public sealed class SegmentMerger
{
    private readonly MMapDirectory _directory;
    private readonly IMergePolicy _mergePolicy;
    private readonly double _softDeleteRetentionSeconds;
    private readonly bool _useCompoundFile;
    private readonly VectorQuantisation _destinationVectorQuantisation;
    private readonly HnswBuildConfig _graphConfig;
    private readonly long _graphSeed;

    internal CodecCatalog FileCatalog { get; set; } = CodecCatalog.Default;

    /// <summary>
    /// Compression policy for the merged segment's stored fields, mirroring the writer's
    /// <see cref="IndexWriterConfig.CompressionPolicy"/>. Default: <see cref="FieldCompressionPolicy.Deflate"/>.
    /// </summary>
    internal FieldCompressionPolicy StoredFieldCompression { get; init; } = FieldCompressionPolicy.Deflate;

    /// <summary>
    /// Documents per stored-field block in the merged segment, mirroring the writer's
    /// <see cref="IndexWriterConfig.StoredFieldBlockSize"/>. Default: 16.
    /// </summary>
    internal int StoredFieldBlockSize { get; init; } = 16;

    /// <summary>
    /// Maximum points per leaf in the merged segment's numeric point trees, mirroring the writer's
    /// <see cref="IndexWriterConfig.BKDMaxLeafSize"/>. Default: 512. Packed spatial trees keep the
    /// leaf size recorded in their source segments.
    /// </summary>
    internal int BKDMaxLeafSize { get; init; } = Codecs.Bkd.BKDWriter.DefaultMaxLeafSize;

    /// <summary>
    /// Whether merged Float32 vector fields receive a rebuilt vector graph (ADR052), mirroring the
    /// writer's <see cref="Indexer.IndexWriterConfig.BuildHnswOnFlush"/>. Default: <c>false</c>.
    /// </summary>
    internal bool BuildVectorGraphs { get; init; }

    /// <summary>Metrics for merged vector graph builds. Default: <see cref="Diagnostics.NullMetricsCollector.Instance"/>.</summary>
    internal Diagnostics.IMetricsCollector Metrics { get; init; } = Diagnostics.NullMetricsCollector.Instance;

    /// <summary>The owning writer's compound packing totals, when the merge belongs to a writer.</summary>
    internal Diagnostics.CompoundPackAccumulator? PackStatistics { get; init; }

    /// <summary>The owning writer's Store trace, when it keeps one.</summary>
    internal Diagnostics.IStoreCheckpointSink? Checkpoints { get; init; }

    /// <summary>Cancels a merged vector graph build between insertions, for example on writer disposal.</summary>
    internal CancellationToken MergeCancellation { get; init; }

    /// <summary>Test-only callback invoked at each cancellation checkpoint with the stage name.</summary>
    internal Action<string>? CheckpointReached { get; init; }

    /// <summary>Default merge threshold: when this many segments exist, merge.</summary>
    public const int DefaultMergeThreshold = 10;

    /// <summary>Has no effect. Postings are written in fixed blocks of 128 documents.</summary>
    [RemoveIn("5.0.0")]
    [Obsolete("Postings are written in fixed blocks of 128 documents, so this setting has no effect. It will be removed in 5.0.")]
    public const int DefaultSkipInterval = 128;

    /// <summary>Default soft-delete retention period in seconds (24 hours).</summary>
    public const double DefaultSoftDeleteRetentionSeconds = 86400.0;

    /// <summary>Initialises a merger bound to the given directory.</summary>
    /// <param name="directory">The directory holding segment files.</param>
    /// <param name="mergePolicy">The merge policy used to select segments for merging.</param>
    /// <param name="softDeleteRetentionSeconds">Minimum seconds to retain soft-deleted documents during merge.</param>
    /// <param name="hnswBuildConfig">Vector graph build parameters, used when merged graphs are enabled (ADR052).</param>
    /// <param name="metrics">Optional metrics collector. Defaults to <see cref="Diagnostics.NullMetricsCollector.Instance"/>.</param>
    /// <param name="useCompoundFile">Whether merged immutable codec files should be packed into a compound file.</param>
    public SegmentMerger(
        MMapDirectory directory,
        IMergePolicy mergePolicy,
        double softDeleteRetentionSeconds = DefaultSoftDeleteRetentionSeconds,
        HnswBuildConfig? hnswBuildConfig = null,
        Diagnostics.IMetricsCollector? metrics = null,
        bool useCompoundFile = false)
        : this(directory, mergePolicy, softDeleteRetentionSeconds, hnswBuildConfig,
            metrics, useCompoundFile, VectorQuantisation.None)
    {
    }

    /// <summary>Initialises a merger bound to the given directory.</summary>
    /// <param name="directory">The directory holding segment files.</param>
    /// <param name="mergePolicy">The merge policy used to select segments for merging.</param>
    /// <param name="skipInterval">Has no effect. Postings are written in fixed blocks of 128 documents.</param>
    /// <param name="softDeleteRetentionSeconds">Minimum seconds to retain soft-deleted documents during merge.</param>
    /// <param name="hnswBuildConfig">Vector graph build parameters, used when merged graphs are enabled (ADR052).</param>
    /// <param name="metrics">Optional metrics collector. Defaults to <see cref="Diagnostics.NullMetricsCollector.Instance"/>.</param>
    /// <param name="useCompoundFile">Whether merged immutable codec files should be packed into a compound file.</param>
    [RemoveIn("5.0.0")]
    [Obsolete("Postings are written in fixed blocks of 128 documents, so skipInterval has no effect. Use the constructor without it. This one will be removed in 5.0.")]
    public SegmentMerger(
        MMapDirectory directory,
        IMergePolicy mergePolicy,
        int skipInterval,
        double softDeleteRetentionSeconds = DefaultSoftDeleteRetentionSeconds,
        HnswBuildConfig? hnswBuildConfig = null,
        Diagnostics.IMetricsCollector? metrics = null,
        bool useCompoundFile = false)
        : this(directory, mergePolicy, softDeleteRetentionSeconds, hnswBuildConfig,
            metrics, useCompoundFile, VectorQuantisation.None)
    {
    }

    internal SegmentMerger(
        MMapDirectory directory,
        IMergePolicy mergePolicy,
        double softDeleteRetentionSeconds,
        HnswBuildConfig? hnswBuildConfig,
        Diagnostics.IMetricsCollector? metrics,
        bool useCompoundFile,
        VectorQuantisation destinationVectorQuantisation,
        long? hnswSeed = null)
    {
        _directory = directory;
        _mergePolicy = mergePolicy ?? new TieredMergePolicy(DefaultMergeThreshold);
        _softDeleteRetentionSeconds = softDeleteRetentionSeconds;
        _useCompoundFile = useCompoundFile;
        _destinationVectorQuantisation = destinationVectorQuantisation;
        _graphConfig = hnswBuildConfig ?? new HnswBuildConfig();
        Metrics = metrics ?? Diagnostics.NullMetricsCollector.Instance;
        _graphSeed = hnswSeed ?? VectorGraphBuilder.DefaultSeed;
    }

    internal SegmentMerger(
        MMapDirectory directory,
        IMergePolicy mergePolicy,
        double softDeleteRetentionSeconds,
        HnswBuildConfig? hnswBuildConfig,
        bool useCompoundFile,
        VectorQuantisation destinationVectorQuantisation,
        long? hnswSeed = null)
        : this(directory, mergePolicy, softDeleteRetentionSeconds, hnswBuildConfig,
            metrics: null,
            useCompoundFile: useCompoundFile,
            destinationVectorQuantisation: destinationVectorQuantisation,
            hnswSeed: hnswSeed)
    {
    }

    /// <summary>Initialises a merger bound to the given directory with the default tiered policy.</summary>
    /// <param name="directory">The directory holding segment files.</param>
    /// <param name="mergeThreshold">Number of segments at one tier before a merge is triggered.</param>
    /// <param name="softDeleteRetentionSeconds">Minimum seconds to retain soft-deleted documents during merge.</param>
    /// <param name="hnswBuildConfig">Vector graph build parameters, used when merged graphs are enabled (ADR052).</param>
    /// <param name="metrics">Optional metrics collector. Defaults to <see cref="Diagnostics.NullMetricsCollector.Instance"/>.</param>
    public SegmentMerger(
        MMapDirectory directory,
        int mergeThreshold,
        double softDeleteRetentionSeconds = DefaultSoftDeleteRetentionSeconds,
        HnswBuildConfig? hnswBuildConfig = null,
        Diagnostics.IMetricsCollector? metrics = null)
        : this(directory, new TieredMergePolicy(mergeThreshold), softDeleteRetentionSeconds, hnswBuildConfig, metrics,
            useCompoundFile: false, VectorQuantisation.None)
    {
    }

    /// <summary>Initialises a merger bound to the given directory with the default tiered policy.</summary>
    /// <param name="directory">The directory holding segment files.</param>
    /// <param name="mergeThreshold">Number of segments at one tier before a merge is triggered.</param>
    /// <param name="skipInterval">Has no effect. Postings are written in fixed blocks of 128 documents.</param>
    /// <param name="softDeleteRetentionSeconds">Minimum seconds to retain soft-deleted documents during merge.</param>
    /// <param name="hnswBuildConfig">Vector graph build parameters, used when merged graphs are enabled (ADR052).</param>
    /// <param name="metrics">Optional metrics collector. Defaults to <see cref="Diagnostics.NullMetricsCollector.Instance"/>.</param>
    [RemoveIn("5.0.0")]
    [Obsolete("Postings are written in fixed blocks of 128 documents, so skipInterval has no effect. Use the constructor without it. This one will be removed in 5.0.")]
    public SegmentMerger(
        MMapDirectory directory,
        int mergeThreshold,
        int skipInterval,
        double softDeleteRetentionSeconds = DefaultSoftDeleteRetentionSeconds,
        HnswBuildConfig? hnswBuildConfig = null,
        Diagnostics.IMetricsCollector? metrics = null)
        : this(directory, new TieredMergePolicy(mergeThreshold), softDeleteRetentionSeconds, hnswBuildConfig, metrics,
            useCompoundFile: false, VectorQuantisation.None)
    {
    }

    /// <summary>
    /// Checks if a merge is needed and performs it. Returns the updated segment list.
    /// </summary>
    public List<SegmentInfo> MaybeMerge(List<SegmentInfo> segments, ref int nextSegmentOrdinal)
        => MaybeMerge(segments, ref nextSegmentOrdinal, new HashSet<string>(StringComparer.Ordinal), commitGeneration: 0);

    internal static void ValidateMergeSources(
        MMapDirectory sourceDirectory,
        IReadOnlyList<SegmentInfo> sourceSegments,
        CodecCatalog catalog,
        VectorQuantisation destinationVectorQuantisation)
    {
        VectorCodecFiles.EnsureCanCreate(destinationVectorQuantisation);
        VectorMutationGuard.EnsureCanRewrite(sourceDirectory, sourceSegments);
        var readers = new Dictionary<string, SegmentReader>(StringComparer.Ordinal);
        try
        {
            foreach (SegmentInfo segment in sourceSegments)
                readers[segment.SegmentId] = new SegmentReader(sourceDirectory, segment, catalog);
            SegmentMergePlanner.ValidateVectorSourceCompatibility(
                sourceSegments, readers, destinationVectorQuantisation);
        }
        finally
        {
            foreach (SegmentReader reader in readers.Values)
                reader.Dispose();
        }
    }

    /// <summary>
    /// Checks if a merge is needed and performs it, excluding segments protected by held snapshots.
    /// </summary>
    /// <param name="segments">The committed segments currently visible to the writer.</param>
    /// <param name="nextSegmentOrdinal">The next segment ordinal to allocate if a merge is performed.</param>
    /// <param name="protectedSegmentIds">Segment IDs that must not be merged or deleted while snapshots are held.</param>
    /// <param name="commitGeneration">The commit generation to assign to the merged segment.</param>
    /// <returns>The original list when no merge is needed; otherwise, a new list containing merged replacements.</returns>
    public List<SegmentInfo> MaybeMerge(
        List<SegmentInfo> segments,
        ref int nextSegmentOrdinal,
        IReadOnlySet<string> protectedSegmentIds,
        int commitGeneration = 0)
    {
        var result = new List<SegmentInfo>(segments);
        bool anyMerged = false;

        while (true)
        {
            var toMerge = MergePolicySelection.Find(_mergePolicy, result, protectedSegmentIds, _softDeleteRetentionSeconds);
            if (toMerge.Count < 2)
                break;

            // Merge policies select candidates by size and deletion density, but document IDs
            // must follow the committed segment order rather than an unstable policy sort.
            var selectedIds = new HashSet<string>(
                toMerge.Select(static segment => segment.SegmentId),
                StringComparer.Ordinal);
            var orderedForMerge = result.Where(segment => selectedIds.Contains(segment.SegmentId)).ToList();
            var merged = MergeSegments(
                orderedForMerge,
                ref nextSegmentOrdinal, commitGeneration);
            if (merged == null)
                break;

            foreach (var seg in toMerge)
                result.Remove(seg);
            result.Add(merged);
            anyMerged = true;
        }

        return anyMerged ? result : segments;
    }

    /// <summary>
    /// The last merge's map from each source segment's document ID to its output document ID,
    /// or -1 for a dropped document, keyed by source segment ID.
    /// </summary>
    internal IReadOnlyDictionary<string, int[]>? LastDocumentMaps { get; private set; }

    /// <summary>
    /// Forces a full merge of all given segments into a single new segment,
    /// bypassing tier-based merge policy. Used by <see cref="IndexWriter.Compact"/>.
    /// </summary>
    /// <param name="segments">All segments to merge into one.</param>
    /// <param name="nextSegmentOrdinal">Ordinal counter for naming the output segment.</param>
    /// <param name="commitGeneration">The commit generation to assign to the merged segment.</param>
    /// <returns>The merged segment, or <c>null</c> if no live documents remain.</returns>
    public SegmentInfo? MergeAll(List<SegmentInfo> segments, ref int nextSegmentOrdinal, int commitGeneration = 0)
    {
        if (segments.Count == 0)
            return null;

        return MergeSegments(segments, ref nextSegmentOrdinal, commitGeneration);
    }

    /// <summary>Whether rewriting the segment on its own would drop deleted documents from it.</summary>
    internal bool HasReclaimableDocuments(SegmentInfo segment)
    {
        if (segment.LiveDocCount == segment.DocCount)
            return false;
        using var reader = new SegmentReader(_directory, segment, FileCatalog);
        return SegmentMergePlanner.DropsAnyDocument(reader, segment, _softDeleteRetentionSeconds);
    }

    private SegmentInfo? MergeSegments(List<SegmentInfo> segments, ref int nextSegmentOrdinal, int commitGeneration)
    {
        var segmentIds = new HashSet<string>(segments.Count, StringComparer.Ordinal);
        foreach (var segment in segments)
        {
            if (!segmentIds.Add(segment.SegmentId))
                throw new ArgumentException($"Segment '{segment.SegmentId}' is listed more than once.", nameof(segments));
        }

        VectorCodecFiles.EnsureCanCreate(_destinationVectorQuantisation);
        VectorMutationGuard.EnsureCanRewrite(_directory, segments);
        foreach (var segment in segments)
            FileContentChecker.EnsureMergeable(_directory, new SegmentDescriptor(segment), FileCatalog, MergeCancellation);
        // Open one SegmentReader per source segment up front and keep it open for the
        // whole merge. The merge has three passes (doc-id remap, field copy, norm copy)
        // and previously each opened its own SegmentReader, tripling mmap creation and
        // file-handle pressure.
        var readers = new Dictionary<string, SegmentReader>(StringComparer.Ordinal);
        try
        {
            foreach (var segInfo in segments)
                readers[segInfo.SegmentId] = new SegmentReader(_directory, segInfo, FileCatalog);

            var spatialFields = SegmentMergePlanner.ResolveSpatialFieldMetadata(segments, readers);
            var newSegId = $"seg_{nextSegmentOrdinal++}";
            var basePath = Path.Combine(_directory.DirectoryPath, newSegId);
            return MergeSegmentsCore(segments, readers, newSegId, basePath, commitGeneration,
                _destinationVectorQuantisation, spatialFields);
        }
        finally
        {
            foreach (var r in readers.Values)
                r.Dispose();
        }
    }

    private SegmentInfo? MergeSegmentsCore(
        List<SegmentInfo> segments, IReadOnlyDictionary<string, SegmentReader> readers,
        string newSegId, string basePath, int commitGeneration, VectorQuantisation destinationVectorQuantisation,
        List<SpatialFieldInfo> spatialFields)
    {
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        using var activity = Diagnostics.LeanCorpusActivitySource.Source.StartActivity(
            Diagnostics.LeanCorpusActivitySource.Merge);
        activity?.SetTag("index.segments_merged", segments.Count);
        activity?.SetTag("index.segment_id", newSegId);
        bool succeeded = false;
        try
        {
            var plan = SegmentMergePlanner.Build(segments, readers, newSegId, basePath,
                commitGeneration, _softDeleteRetentionSeconds, destinationVectorQuantisation, spatialFields);
            if (plan is null)
            {
                succeeded = true;
                activity?.SetTag("index.doc_count", 0);
                return null;
            }

            var merged = WriteMergedSegment(plan);
            LastDocumentMaps = plan.DocumentMap.Sources.ToDictionary(
                static source => source.Seg.SegmentId, static source => source.DocIdMap, StringComparer.Ordinal);
            succeeded = true;
            activity?.SetTag("index.doc_count", merged.DocCount);
            try
            {
                Metrics.RecordMerge(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt), segments.Count);
            }
            catch (Exception exception)
            {
                // The merge is finished. Losing it to a caller's metrics would leave its files behind.
                Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "merge metrics");
            }
            return merged;
        }
        finally
        {
            activity?.SetTag("index.merge.succeeded", succeeded);
        }
    }

    private SegmentInfo WriteMergedSegment(SegmentMergePlan plan)
    {
        try
        {
            Checkpoint("postings");
            SegmentMergePostingsWriter.Write(plan, FileCatalog, () => Checkpoint("postings"));
            var columns = new SegmentMergeDocValuesWriter.State(plan.TotalDocs, plan.HasBlocks);
            var vectors = new SegmentMergeVectorWriter.State(plan.TotalDocs);
            using var spatial = new SegmentMergeSpatialWriter.State(plan.TotalDocs);
            Checkpoint("stored");
            SegmentMergeStoredPayloadWriter.Write(plan, FileCatalog, StoredFieldCompression, StoredFieldBlockSize,
                columns, vectors, spatial, () => Checkpoint("stored"));
            Checkpoint("doc-values");
            SegmentMergeDocValuesWriter.Write(plan, columns, () => Checkpoint("doc-values"));
            Checkpoint("vectors");
            var vectorWriter = new SegmentMergeVectorWriter();
            var vectorFields = vectorWriter.Write(plan, vectors,
                BuildVectorGraphs
                    ? new SegmentMergeVectorWriter.GraphSettings(_graphConfig, _graphSeed, Metrics, MergeCancellation)
                    : null, () => Checkpoint("vectors"));
            Checkpoint("spatial");
            SegmentMergeSpatialWriter.Write(plan, columns, spatial, BKDMaxLeafSize, () => Checkpoint("spatial"));
            Checkpoint("finalise");
            return SegmentMergeFinaliser.Finish(plan, vectorFields, _directory, FileCatalog, _useCompoundFile, PackStatistics, Checkpoints);
        }
        catch
        {
            SegmentMergeFinaliser.Cleanup(_directory, plan.SegmentId, FileCatalog);
            throw;
        }
    }

    /// <summary>
    /// Merge cancellation checkpoint. Throws <see cref="OperationCanceledException"/> when the writer is
    /// being disposed; <see cref="WriteMergedSegment"/> then deletes the partial output.
    /// </summary>
    private void Checkpoint(string stage)
    {
        CheckpointReached?.Invoke(stage);
        MergeCancellation.ThrowIfCancellationRequested();
    }

    internal void CleanupSegmentFiles(SegmentInfo seg)
    {
        SegmentFileSet.Enumerate(_directory.DirectoryPath, seg.SegmentId, FileCatalog)
            .DeleteAllOwnedFiles(_directory, "merge segment file cleanup");
    }

    /// <summary>
    /// Merges segments from a foreign directory into a single new segment in the target directory.
    /// Used by <see cref="IndexWriter.AddIndexes"/>.
    /// </summary>
    public SegmentInfo? MergeSegmentsFromDirectory(
        MMapDirectory sourceDirectory,
        List<SegmentInfo> sourceSegments,
        ref int nextSegmentOrdinal,
        IndexWriterConfig config,
        int commitGeneration = 0)
    {
        VectorCodecFiles.EnsureCanCreate(config.VectorQuantisation);
        VectorMutationGuard.EnsureCanRewrite(sourceDirectory, sourceSegments);
        var readers = new Dictionary<string, SegmentReader>(StringComparer.Ordinal);
        try
        {
            foreach (var segInfo in sourceSegments)
                readers[segInfo.SegmentId] = new SegmentReader(sourceDirectory, segInfo, config.CodecCatalog);

            SegmentMergePlanner.ValidateVectorSourceCompatibility(
                sourceSegments, readers, config.VectorQuantisation);

            var spatialFields = SegmentMergePlanner.ResolveSpatialFieldMetadata(sourceSegments, readers);
            var newSegId = $"seg_{nextSegmentOrdinal++}";
            var basePath = Path.Combine(_directory.DirectoryPath, newSegId);
            return MergeSegmentsCore(sourceSegments, readers, newSegId, basePath, commitGeneration,
                config.VectorQuantisation, spatialFields);
        }
        finally
        {
            foreach (var r in readers.Values)
                r.Dispose();
        }
    }

}
