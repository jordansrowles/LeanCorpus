using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    /// <summary>Gets the latest locally published commit generation.</summary>
    public int CurrentCommitGeneration => Volatile.Read(ref _publishedGeneration);

    /// <summary>Gets the content token for the latest locally published commit.</summary>
    public long CurrentContentToken => Volatile.Read(ref _publishedContentToken);

    internal void RecordPublication(int generation)
    {
        Volatile.Write(ref _publishedContentToken, _contentToken);
        Volatile.Write(ref _publishedGeneration, generation);
    }

    /// <summary>
    /// Gets a bounded breakdown of this writer's most recent commit-publishing operation: phase
    /// timings, durability candidates and persistence requests, directory barrier results,
    /// compound packing and the reopen durability baseline. <see langword="null"/> until the first
    /// <see cref="Commit"/>, <see cref="PrepareCommit"/>, compaction or forced merge. A failed
    /// operation is reported with the evidence of the phases it completed.
    /// </summary>
    public Diagnostics.CommitDiagnostics? LastCommitDiagnostics => Volatile.Read(ref _lastCommitDiagnostics);

    private Diagnostics.CommitDiagnostics? _lastCommitDiagnostics;
    private IReadOnlyList<Diagnostics.StoreCheckpointRecord> _lastCommitCheckpoints = [];

    /// <summary>
    /// Captures a point-in-time view of this writer's Store state: the directory snapshot, the last
    /// commit diagnostics, the reopen durability baseline and, when <see cref="IndexWriterConfig.StoreTraceLevel"/>
    /// keeps one, the bounded Store trace. Capturing is observational and does no filesystem work
    /// while Store locks are held.
    /// </summary>
    /// <param name="options">What to include. File names and paths are omitted by default.</param>
    public Diagnostics.StoreDiagnosticSnapshot CaptureStoreDiagnostics(Diagnostics.StoreSnapshotOptions? options = null)
    {
        var snapshot = _directory.CaptureDiagnostics(options);
        var (trace, dropped) = Trace?.Snapshot() ?? ([], 0);
        return snapshot with
        {
            LastCommit = LastCommitDiagnostics,
            DurabilityBaseline = DurabilityBaseline,
            Trace = trace,
            DroppedTraceEvents = dropped,
        };
    }

    /// <summary>The bounded Store trace, or <see langword="null"/> at <see cref="Diagnostics.StoreTraceLevel.Summary"/>.</summary>
    internal Diagnostics.StoreTrace? Trace => _storeTrace;

    private Diagnostics.StoreTrace? _storeTrace;

    /// <summary>The writer's running compound packing totals (flushes and merges).</summary>
    internal Diagnostics.CompoundPackAccumulator CompoundPacks { get; } = new();

    /// <summary>The pack totals when the previous commit-publishing operation finished.</summary>
    internal Diagnostics.CompoundPackTotals PackTotalsAtLastOperation { get; set; }

    /// <summary>The commit-publishing operation in progress, owned by the write lock holder.</summary>
    internal Diagnostics.CommitDiagnosticsContext? ActiveCommit { get; set; }

    /// <summary>The reopen durability baseline established when the writer opened its index.</summary>
    internal Diagnostics.DurabilityBaselineDiagnostics DurabilityBaseline { get; set; } =
        new(OpenedGeneration: -1, Required: false, FilesExamined: 0, FilesRegistered: 0, ConsumedByOperation: false);

    /// <summary>Whether a durable commit has yet to persist the reopen durability baseline.</summary>
    internal bool DurabilityBaselinePending { get; set; }

    /// <summary>Checkpoints reached by the most recent commit-publishing operation, in order.</summary>
    internal IReadOnlyList<Diagnostics.StoreCheckpointRecord> LastCommitCheckpoints => Volatile.Read(ref _lastCommitCheckpoints);

    internal void PublishCommitDiagnostics(
        Diagnostics.CommitDiagnostics diagnostics,
        IReadOnlyList<Diagnostics.StoreCheckpointRecord> checkpoints)
    {
        Volatile.Write(ref _lastCommitCheckpoints, checkpoints);
        Volatile.Write(ref _lastCommitDiagnostics, diagnostics);
    }

    internal MMapDirectory Directory => _directory;
    internal IndexWriterConfig Config => _config;
    internal IAnalyser DefaultAnalyser => _defaultAnalyser;
    internal Lock WriteLock => _writeLock;
    internal CancellationTokenSource MergeCts => _mergeCts;
    internal Lock MergeLock => _mergeLock;
    internal Lock MergeIoLock => _mergeIoLock;



    /// <summary>
    /// Reserves one globally unique segment ordinal. Every segment-producing
    /// path uses this allocator so detached flushes cannot collide with merges.
    /// </summary>
    internal int ReserveSegmentOrdinal()
        => Interlocked.Increment(ref _nextSegmentOrdinal) - 1;

    /// <summary>
    /// Reserves a contiguous globally unique ordinal range and returns its start.
    /// </summary>
    internal int ReserveSegmentOrdinalRange(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return Interlocked.Add(ref _nextSegmentOrdinal, count) - count;
    }

    /// <summary>Initialises ordinal allocation while reopening an index.</summary>
    internal void InitialiseNextSegmentOrdinal(int nextOrdinal)
        => Volatile.Write(ref _nextSegmentOrdinal, nextOrdinal);
    internal ref int CommitGeneration => ref _commitGeneration;
    internal ref long ContentToken => ref _contentToken;
    internal ref bool ContentChangedSinceCommit => ref _contentChangedSinceCommit;
    internal ref int PreparedGeneration => ref _preparedGeneration;
    internal ref long PreparedContentToken => ref _preparedContentToken;
    internal ref long PreparedRollbackContentToken => ref _preparedRollbackContentToken;

    /// <summary>The published segments to return to when the prepared commit is rolled back.</summary>
    internal ref List<SegmentInfo>? PreparedSegments => ref _preparedSegments;

    /// <summary>The segments of the prepared commit as they were then. Any other segment was added after preparing.</summary>
    internal IReadOnlyList<SegmentInfo> StagedSegments { get; set; } = [];

    /// <summary>Segments this writer opened, or whose files it has recorded as checked. Guarded by the write lock.</summary>
    internal HashSet<string> CheckedSegmentIds { get; } = new(StringComparer.Ordinal);
    internal ref int FlushElection => ref _flushElection;
    internal ref int SemaphoreSlotsHeld => ref _semaphoreSlotsHeld;
    internal ref long ActiveDwptBytes => ref _activeDwptBytes;
    internal ref long PendingFlushBytes => ref _pendingFlushBytes;
    internal ref Task? MergeTask => ref _mergeTask;
    internal List<Task> MergeTasks => _mergeTasks;
    internal HashSet<string> ReservedMergeSegments => _reservedMergeSegments;

    /// <summary>Total bytes of segments reserved by scheduled merges; updated with <see cref="Interlocked"/>.</summary>
    internal long ReservedMergeBytes;

    /// <summary>Background merges scheduled and not yet finished; bounds <see cref="IndexWriterConfig.MaxConcurrentMerges"/>.</summary>
    internal int RunningMergeCount;

    /// <summary>The numbers that the segments of this writer give their stored fields.</summary>
    internal readonly StoredFieldNumbering StoredFieldNumbering = new();

    /// <summary>Operations that wait until no merge is running. Guarded by <see cref="MergeLock"/>; no merge starts while there are any.</summary>
    internal int MergeWaiterCount;
    internal HashSet<string> ObsoleteMergeSegments => _obsoleteMergeSegments;

    /// <summary>The segments that <see cref="GetNrtSegments"/> returned since the last commit. The write lock guards it.</summary>
    internal HashSet<string> HandedOutSegments { get; } = new(StringComparer.Ordinal);

    /// <summary>Merge outputs adopted since the last published commit; guarded by the write lock.</summary>
    internal HashSet<string> UnpublishedMergeOutputs => _unpublishedMergeOutputs;
    internal int ResolvedIndexingConcurrency => _resolvedIndexingConcurrency;

    internal List<SegmentInfo> CommittedSegments => _committedSegments;

    /// <summary>Records and enforces each analysed field's analysis identity (ADR051).</summary>
    internal AnalysisIdentityTracker AnalysisIdentities { get; set; } = null!;

    /// <summary>The field usages this writer builds structures for (ADR060).</summary>
    internal FieldUsageTracker FieldUsages { get; set; } = null!;

    internal List<DeleteTerm> PendingDeletes => _deleteQueue.GetOrderedList();
    internal PendingDeleteQueue DeleteQueue => _deleteQueue;
    internal AdmissionSequence AdmissionSequence => _admissionSequence;
    internal SegmentDeleteFilters SegmentDeleteFilters => _segmentDeleteFilters;

    /// <summary>Returns or creates a compact field ordinal for the given field name.</summary>
    internal int GetFieldOrdinal(string fieldName)
    {
        if (!_fieldOrdinals.TryGetValue(fieldName, out int ordinal))
        {
            ordinal = _fieldOrdinals.Count;
            _fieldOrdinals[fieldName] = ordinal;
        }
        return ordinal;
    }

    internal Dictionary<string, int> FieldOrdinals => _fieldOrdinals;
    internal List<IndexSnapshot> HeldSnapshots => _heldSnapshots;
    internal DocumentsWriterPerThread[]? DwptPool { get; set; }

    internal SemaphoreSlim? BackpressureSemaphore => _backpressureSemaphore;

    /// <summary>
    /// Serialises multi-permit acquisition for document blocks. Without it, concurrent blocks
    /// can each hold part of the admission permits while none can complete (#166).
    /// </summary>
    internal SemaphoreSlim? BlockAdmissionGate => _blockAdmissionGate;
    internal SpatialKindRegistry SpatialKinds => _spatialKinds;

    /// <summary>Lets a test write an index whose spatial fields hold several kinds, as LeanCorpus 4.x could.</summary>
    internal bool AcceptsAnySpatialKindForTests { get; init; }

    internal SemaphoreSlim? BackpressureSemaphoreForTests => _backpressureSemaphore;

    internal CancellationToken ShutdownToken => _shutdownToken;
    internal bool IsClosing => Volatile.Read(ref _closing) != 0;

    internal bool WriteLockOwned => Volatile.Read(ref _writeLockReleased) == 0;
    internal int ActiveMergeCount { get { lock (_mergeLock) return _mergeTasks.Count(static task => !task.IsCompleted); } }

    /// <summary>Gets or sets how long disposal waits for running operations before it fails. For tests.</summary>
    internal TimeSpan DisposeTimeout { get; set; }

    internal bool DisposalCompleted => Volatile.Read(ref _disposed) != 0;

    internal bool IsFaulted => Volatile.Read(ref _indexingFailed) != 0;

    internal Exception? IndexingFailure => Volatile.Read(ref _indexingFailure);
    internal int InFlightIndexingOperationsForTests => _indexingOperations.ActiveCount;

    internal bool AsyncWriteConsumerStartedForTests
    {
        get
        {
            lock (_asyncWriteLock)
                return _asyncWriteConsumer is not null;
        }
    }

    internal FlushCoordinator FlushCoordinator => _flushCoordinator;
    internal ref int ActiveFlushCount => ref _activeFlushCount;
}
