using Rowles.LeanCorpus.Annotations;
using System.Threading.Channels;
using System.Runtime.ExceptionServices;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Accepts documents, analyses text fields, buffers in memory,
/// and flushes immutable segments to disk.
/// Coordinates commit, backpressure, merge, snapshot, deletion, and DWPT subsystems
/// via dedicated manager classes.
/// </summary>
public sealed partial class IndexWriter : IDisposable
{
    private static readonly TimeSpan DefaultDisposeTimeout = TimeSpan.FromSeconds(30);

    private readonly MMapDirectory _directory;
    private readonly IndexWriterConfig _config;
    private readonly IAnalyser _defaultAnalyser;
    private readonly int _resolvedIndexingConcurrency;
    private readonly Lock _vectorDimensionLock = new();
    private readonly Dictionary<string, int> _vectorDimensions = new(StringComparer.Ordinal);
    private readonly SpatialKindRegistry _spatialKinds = new();
    private readonly HashSet<string> _documentVectorFields = new(StringComparer.Ordinal);

    #region Commit state


    private int _nextSegmentOrdinal;
    private int _publishedGeneration;
    private long _publishedContentToken;
    private int _commitGeneration;
    private long _contentToken;
    private bool _contentChangedSinceCommit;
    private int _preparedGeneration = -1;
    private List<SegmentInfo>? _preparedSegments;
    private long _preparedContentToken;
    private long _preparedRollbackContentToken;
    private readonly List<SegmentInfo> _committedSegments = [];
    private PendingDeleteQueue _deleteQueue = new();
    private PendingDeleteQueue? _deletesSincePrepare;
    private readonly AdmissionSequence _admissionSequence = new();
    private readonly SegmentDeleteFilters _segmentDeleteFilters = new();
    private readonly Dictionary<string, int> _fieldOrdinals = new(StringComparer.Ordinal);

    #endregion

    // Backpressure state
    private SemaphoreSlim? _backpressureSemaphore;
    private SemaphoreSlim? _blockAdmissionGate;
    private int _flushElection;
    private int _semaphoreSlotsHeld;
    private long _activeDwptBytes;
    private long _pendingFlushBytes;

    #region Merge state

    private Task? _mergeTask;
    private readonly List<Task> _mergeTasks = [];
    private readonly HashSet<string> _reservedMergeSegments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _obsoleteMergeSegments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unpublishedMergeOutputs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _mergeCts = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly CancellationToken _shutdownToken;
    private readonly Lock _mergeLock = new();
    // One commit, refresh, snapshot, rollback, import or merge by a caller at a time. It is taken before the write lock,
    // which a commit or refresh lets go of while buffered documents are written.
    private readonly Lock _commitLock = new();

    #endregion

    // Snapshot state
    private readonly List<IndexSnapshot> _heldSnapshots = [];

    // Detached flush state
    private readonly FlushCoordinator _flushCoordinator;
    private int _activeFlushCount;

    #region Async write channel

    private readonly Lock _asyncWriteLock = new();
    private Channel<AsyncWriteCommand>? _asyncWriteChannel;
    private Task? _asyncWriteConsumer;
    private AutoResetEvent? _asyncWriteAvailable;
    private readonly Action? _beforeAsyncConsumerExit;
    private int _queuedAsyncWrites;

    #endregion

    private readonly Lock _writeLock = new();
    private readonly Lock _disposeLock = new();
    private readonly OperationDrain _indexingOperations = new();
    private int _disposed;      // 0 = resources remain owned, 1 = teardown completed

    private int _closing;       // 0 = open, 1 = Dispose has started draining (prevents TOCTOU)

    private int _indexingFailed;
    private int _failureReconciliationOwner;
    private Exception? _indexingFailure;
    private readonly Stream _writeLockFile;
    private int _writeLockReleased;

    /// <summary>
    /// Initialises a new <see cref="IndexWriter"/> for the given directory with the specified configuration.
    /// Acquires an exclusive write lock on the directory. Only one writer may be open per directory at a time.
    /// </summary>
    /// <param name="directory">The directory where index files will be written.</param>
    /// <param name="config">Writer configuration including analyser, flush thresholds, and deletion policy.</param>
    /// <exception cref="WriteLockException">Thrown if another <see cref="IndexWriter"/> already holds the write lock for this directory.</exception>
    public IndexWriter(MMapDirectory directory, IndexWriterConfig config)
        : this(directory, config, DefaultDisposeTimeout)
    {
    }

    internal IndexWriter(MMapDirectory directory, IndexWriterConfig config, TimeSpan disposeTimeout,
        Action? beforeAsyncConsumerExit = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(disposeTimeout, TimeSpan.Zero);
        config.Validate();
        CompressionCodecRegistry.MarkIndexOpened();

        _directory = directory;
        _config = config;
        _storeTrace = config.StoreTraceLevel == Diagnostics.StoreTraceLevel.Summary
            ? null
            : new Diagnostics.StoreTrace(config.StoreTraceLevel);
        _resolvedIndexingConcurrency = config.IndexingConcurrency == 0
            ? (OperatingSystem.IsBrowser() ? 1 : Math.Max(1, Environment.ProcessorCount))
            : config.IndexingConcurrency;
        DisposeTimeout = disposeTimeout;
        _beforeAsyncConsumerExit = beforeAsyncConsumerExit;
        _shutdownToken = _shutdownCts.Token;
        _flushCoordinator = new FlushCoordinator(this);

        // Stop words configured on the writer replace those of a StandardAnalyser.
        _defaultAnalyser = config.DefaultAnalyser is StandardAnalyser && config.StopWords is not null
            ? new StandardAnalyser(stopWords: config.StopWords)
            : config.DefaultAnalyser;

        // Acquire exclusive write lock for this directory
        var lockPath = Path.Combine(directory.DirectoryPath, "write.lock");
        Stream writeLockFile;
        try
        {
            writeLockFile = FileOpenRetry.OpenWriteLock(lockPath);
        }
        catch (IOException)
        {
            throw new WriteLockException(directory.DirectoryPath);
        }

        try
        {
            _writeLockFile = writeLockFile;

            // Initialize backpressure semaphore if MaxQueuedDocs > 0
            if (config.MaxQueuedDocs > 0)
            {
                _backpressureSemaphore = new SemaphoreSlim(config.MaxQueuedDocs, config.MaxQueuedDocs);
                _blockAdmissionGate = new SemaphoreSlim(1, 1);
            }
            // Load existing commit state if present
            CommitManager.LoadLatestCommit(this);
            foreach (var segment in _committedSegments)
            {
                foreach (var vectorField in segment.VectorFields)
                    _vectorDimensions.TryAdd(vectorField.FieldName, vectorField.Dimension);
                _spatialKinds.AddSegment(segment);
            }
            DwptManager.InitialiseDwptPool(this);
        }
        catch
        {
            _backpressureSemaphore?.Dispose();
            _blockAdmissionGate?.Dispose();
            FileOpenRetry.ReleaseWriteLock(writeLockFile, lockPath);
            throw;
        }

        // The asynchronous write channel is created on first use. Most writers use
        // the synchronous API and must not depend on a thread-pool worker at disposal.
    }


    public bool HasPreparedCommit => _preparedGeneration >= 0;

    /// <summary>Adds one document to the index.</summary>
    /// <remarks>
    /// When <see cref="IndexWriterConfig.TokenBudgetPolicy"/> is
    /// <see cref="Analysis.TokenBudgetPolicy.Reject"/>, a token-budget failure rejects
    /// only this document and does not make the writer unusable. The same holds when an analyser or
    /// character filter throws: the exception reaches the caller, and the document is left out.
    /// </remarks>
    public void AddDocument(LeanDocument doc)
        => DwptManager.AddDocument(this, doc);

    /// <summary>Adds documents sequentially in list order.</summary>
    /// <remarks>
    /// This operation is not atomic. If a document is rejected, documents accepted
    /// earlier in the list remain buffered and may be committed.
    /// </remarks>
    public void AddDocuments(IReadOnlyList<LeanDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        for (int i = 0; i < documents.Count; i++)
            DwptManager.AddDocument(this, documents[i]);
    }

    /// <summary>Adds an adjacent child-parent document block.</summary>
    /// <remarks>
    /// The block is added as a whole or not at all, also when an analyser throws part way through one
    /// of its documents. Document blocks are
    /// not supported when <see cref="IndexWriterConfig.IndexSort"/> is configured,
    /// because physical sorting would break the adjacency required by block joins.
    /// </remarks>
    public void AddDocumentBlock(IReadOnlyList<LeanDocument> block)
        => DwptManager.AddDocumentBlock(this, block);

    /// <summary>
    /// Atomically deletes every document containing <paramref name="term"/> in
    /// <paramref name="field"/> and adds <paramref name="replacement"/>.
    /// </summary>
    /// <remarks>
    /// The delete applies only to documents added before this call (ADR061), so the replacement
    /// survives even when it contains the term. Neither change is visible to committed readers
    /// until the next commit.
    /// </remarks>
    public void UpdateDocument(string field, string term, LeanDocument replacement)
    {
        ValidateDeleteTerm(field, term);
        EnterIndexingOperation();
        try
        {
            ValidateDocument(replacement);
            // The write lock orders concurrent updates of the same term: the later
            // update's delete always follows the earlier update's replacement.
            lock (_writeLock)
                DwptManager.ReplaceDocument(this, replacement, () => QueueDelete(field, term, isSoftDelete: false));
            ThrottleForMerge();
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    /// <summary>
    /// Atomically deletes every document matching <paramref name="query"/> and adds
    /// <paramref name="replacement"/>.
    /// </summary>
    /// <remarks>
    /// The query keeps its search semantics: every <see cref="Occur.Must"/> clause must match and
    /// <see cref="Occur.MustNot"/> clauses exclude documents. The delete applies only to documents
    /// added before this call (ADR061), so the replacement survives even when it matches.
    /// The query is evaluated when deletes are applied, so it must not be changed after this call.
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// The query ranks or limits its matches across the whole index (vector, more-like-this or
    /// reciprocal rank fusion queries), or cannot be executed.
    /// </exception>
    public void UpdateDocuments(Query query, LeanDocument replacement)
    {
        ArgumentNullException.ThrowIfNull(query);
        EnterIndexingOperation();
        try
        {
            ValidateDocument(replacement);
            ValidateDeleteQuery(query);
            lock (_writeLock)
                DwptManager.ReplaceDocument(this, replacement, () => QueueQueryDelete(query, isSoftDelete: false));
            ThrottleForMerge();
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    /// <summary>
    /// Adds every document of another index. The source needs a commit, and is not changed.
    /// </summary>
    /// <param name="sourceDirectory">The index to import.</param>
    /// <remarks>
    /// The source's text must have been analysed as this writer would analyse it. Otherwise the import is refused and
    /// changes nothing, unless <see cref="IndexWriterConfig.AcceptAnalysisIdentityChanges"/> is set.
    /// </remarks>
    /// <exception cref="InvalidDataException">The source has no valid commit, or cannot be imported.</exception>
    /// <exception cref="AnalysisIdentityMismatchException">
    /// A field of the source was analysed differently, or in a way that was not recorded (LeanCorpus 3.x or earlier).
    /// </exception>
    /// <exception cref="ArgumentException">A vector field has another dimension here.</exception>
    /// <exception cref="InvalidOperationException">A spatial field holds another kind of value here.</exception>
    public void AddIndexes(MMapDirectory sourceDirectory)
    {
        EnterIndexingOperation();
        try
        {
            var recovery = IndexRecovery.RecoverLatestCommit(
                sourceDirectory.DirectoryPath,
                cleanupOrphans: false,
                catalog: _config.CodecCatalog);
            if (recovery is null)
                throw new InvalidDataException(
                    $"No valid commit found in source directory '{sourceDirectory.DirectoryPath}'.");

            IndexOpenGuard.EnsureCanOpenSegments(
                sourceDirectory,
                recovery.SegmentIds,
                _config.CompatibilityMode,
                forWriting: false,
                _config.CodecCatalog);

            var sourceSegments = recovery.SegmentInfos
                .Select(static segment => segment.DeepCopy())
                .ToList();

            List<(string Field, SpatialFieldKind Kind)> incomingKinds = SegmentMerger.ValidateMergeSources(
                    sourceDirectory, sourceSegments, _config.CodecCatalog, _config.VectorQuantisation)
                .ConvertAll(static field => (field.FieldName, field.Kind));

            var incomingDimensions = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var segment in sourceSegments)
            {
                foreach (var field in segment.VectorFields)
                {
                    if (incomingDimensions.TryGetValue(field.FieldName, out int dimension)
                        && dimension != field.Dimension)
                        throw new InvalidDataException($"Source vector field '{field.FieldName}' has incompatible dimensions.");
                    incomingDimensions[field.FieldName] = field.Dimension;
                }
            }

            lock (_commitLock)
            lock (_writeLock)
            {
                AnalysisIdentities.EnsureImport(recovery.FieldAnalysisIdentities, sourceSegments);

                // Reject incompatible imports before flushing. Do not hold the registry
                // lock while waiting for DWPTs: admission acquires it from inside a DWPT.
                foreach ((string field, SpatialFieldKind kind) in incomingKinds)
                    EnsureSpatialKindAccepted(field, kind);
                lock (_vectorDimensionLock)
                    EnsureImportedVectorDimensionsMatch(incomingDimensions);

                DwptManager.FlushDwptPool(this);
                DwptManager.WaitForPendingFlushes(this);

                lock (_vectorDimensionLock)
                {
                    // Admission may have registered a field during the flush barrier.
                    EnsureImportedVectorDimensionsMatch(incomingDimensions);
                    _spatialKinds.Reserve(incomingKinds);
                    var merger = new SegmentMerger(_directory, _config.MergePolicy,
                        _config.EffectiveSoftDeleteRetentionSeconds, _config.HnswBuildConfig,
                        useCompoundFile: _config.UseCompoundFile,
                        destinationVectorQuantisation: _config.VectorQuantisation,
                        hnswSeed: _config.HnswSeed)
                    {
                        FileCatalog = _config.CodecCatalog,
                        StoredFieldCompression = _config.CompressionPolicy,
                        StoredFieldBlockSize = _config.StoredFieldBlockSize,
                        BKDMaxLeafSize = _config.BKDMaxLeafSize,
                        BuildVectorGraphs = _config.BuildHnswOnFlush,
                        Metrics = _config.Metrics,
                        PackStatistics = CompoundPacks,
                        Checkpoints = Trace,
                        MergeCancellation = _mergeCts.Token,
                        CheckpointReached = MergeCheckpointObserver
                    };
                    int localOrdinal = ReserveSegmentOrdinalRange(sourceSegments.Count + 8);

                    var merged = merger.MergeSegmentsFromDirectory(
                        sourceDirectory, sourceSegments, ref localOrdinal, _config, _commitGeneration);
                    if (merged is not null)
                    {
                        _committedSegments.Add(merged);
                        _spatialKinds.AddSegment(merged);
                        AnalysisIdentities.RecordImport(recovery.FieldAnalysisIdentities);
                        // Later documents build what the imported content serves (ADR060). The source
                        // commit's declaration is preferred; the merged segment's record covers a source
                        // commit that has none.
                        var importedUsages = recovery.FieldUsages ?? merged.FieldUsages;
                        if (importedUsages is not null)
                            FieldUsages.Adopt(importedUsages);
                        // Imported documents are admitted now: earlier queued deletes do not apply.
                        if (HasOrderedDeletes)
                            _segmentDeleteFilters.MarkResolved(merged.SegmentId, _admissionSequence.Current);
                        foreach (var (fieldName, dimension) in incomingDimensions)
                            _vectorDimensions.TryAdd(fieldName, dimension);
                        _contentChangedSinceCommit = true;
                    }
                }
            }
        }
        catch (OperationCanceledException exception) when (_mergeCts.IsCancellationRequested)
        {
            throw ClosedDuringMerge(exception);
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    public void Commit()
    {
        if (Volatile.Read(ref _indexingFailed) != 0)
        {
            // A background physical flush may have failed before this barrier
            // entered. Terminalise its coordinator state first, so Dispose does
            // not encounter the same already-observed failure a second time.
            if (_flushCoordinator.HasPendingFlush)
            {
                DwptManager.ReconcileFatalFailure(this);
                lock (_writeLock)
                    DwptManager.WaitForPendingFlushes(this);
            }
        }
        ThrowIfIndexingFailedWithCause();
        EnterIndexingOperation();
        try
        {
            CommitManager.CommitWithLocks(this);
        }
        catch
        {
            // A detached physical flush can fail after the pre-entry check but
            // while this commit is draining it. This operation remains active,
            // so retain its lease while reconciling the poisoned DWPT state.
            if (Volatile.Read(ref _indexingFailed) != 0)
                DwptManager.ReconcileFatalFailure(this);
            throw;
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    /// <summary>
    /// Writes a commit with every change so far, without publishing it. <see cref="Commit"/> publishes it and
    /// <see cref="Rollback"/> abandons it. Changes made after this call belong to the next commit either way.
    /// </summary>
    public void PrepareCommit()
    {
        ThrowIfIndexingFailedWithCause();
        EnterIndexingOperation();
        try
        {
            CommitManager.PrepareCommit(this);
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    /// <summary>
    /// Abandons the commit written by <see cref="PrepareCommit"/>. Changes made after that call are kept for the next
    /// commit. Does nothing when no commit is prepared.
    /// </summary>
    public void Rollback()
    {
        EnterIndexingOperation();
        try
        {
            lock (_commitLock)
            lock (_writeLock)
            {
                CommitManager.RollbackPrepared(this);
            }
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    /// <summary>
    /// Blocks until no background merge is running, including merges scheduled while waiting. Adding documents schedules
    /// merges, so this can take as long as other threads keep adding.
    /// Merged segments are not published until the next commit, <see cref="ForceMerge"/> or
    /// <see cref="Compact"/>.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting; running merges continue.</param>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The writer is closing or disposed.</exception>
    public void WaitForMerges(CancellationToken cancellationToken = default)
    {
        ThrowIfClosingOrDisposed();
        while (true)
        {
            Task[] running;
            lock (_mergeLock)
                running = _mergeTasks.Where(static task => !task.IsCompleted).ToArray();
            if (running.Length == 0)
                return;

            try
            {
                Task.WaitAll(running, cancellationToken);
            }
            catch (AggregateException)
            {
                // Background merges record their own failures on the writer; a cancelled merge is not an error.
            }
        }
    }

    public int Compact()
    {
        EnterIndexingOperation();
        try
        {
            return CommitManager.CompactWithLocks(this);
        }
        catch (OperationCanceledException exception) when (_mergeCts.IsCancellationRequested)
        {
            throw ClosedDuringMerge(exception);
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    // Only closing the writer cancels merges, and every other call that finds it closed gets this exception.
    private static ObjectDisposedException ClosedDuringMerge(OperationCanceledException exception)
        => new("The writer was closed before the merge finished. Nothing of the merge was kept.", exception);

    public int ForceMerge(int maxSegments)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegments, 1);
        EnterIndexingOperation();
        try
        {
            return CommitManager.ForceMerge(this, maxSegments);
        }
        catch (OperationCanceledException exception) when (_mergeCts.IsCancellationRequested)
        {
            throw ClosedDuringMerge(exception);
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    /// <summary>
    /// Publishes the buffered documents and queued deletes to this writer, without committing, and returns its segments.
    /// Their files stay until the next commit, so open a searcher on the list before then. Use <see cref="CreateSnapshot"/>
    /// to keep them for longer.
    /// </summary>
    public IReadOnlyList<SegmentInfo> GetNrtSegments()
    {
        ThrowIfClosingOrDisposed();
        ThrowIfIndexingFailedWithCause();
        // Applying deletes writes files, so closing must wait for this before another writer may open.
        EnterIndexingOperation();
        try
        {
            var segments = SnapshotManager.GetNrtSegments(this);
            FlushCoordinator.OfferForMerging();
            return segments;
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    public IndexSnapshot CreateSnapshot()
    {
        ThrowIfClosingOrDisposed();
        ThrowIfIndexingFailedWithCause();
        EnterIndexingOperation();
        try
        {
            return SnapshotManager.CreateSnapshot(this);
        }
        finally
        {
            ExitIndexingOperation();
        }
    }

    public void ReleaseSnapshot(IndexSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        // Once the writer is closing, the files may belong to another writer, which looks after them.
        bool open = _indexingOperations.TryEnter();
        try
        {
            SnapshotManager.ReleaseSnapshot(this, snapshot, deleteUnusedFiles: open);
        }
        finally
        {
            if (open)
                ExitIndexingOperation();
        }
    }

    public IndexBackupManifest CreateBackupManifest(IndexSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ThrowIfClosingOrDisposed();
        return SnapshotManager.CreateBackupManifest(snapshot, _directory.DirectoryPath);
    }

    public IndexBackupResult BackupSnapshot(
        IndexSnapshot snapshot,
        string backupDirectoryPath,
        IndexBackupOptions? options = null)
        => BackupSnapshot(snapshot, backupDirectoryPath, options, CancellationToken.None);

    public IndexBackupResult BackupSnapshot(
        IndexSnapshot snapshot,
        string backupDirectoryPath,
        CancellationToken cancellationToken)
        => BackupSnapshot(snapshot, backupDirectoryPath, null, cancellationToken);

    public IndexBackupResult BackupSnapshot(
        IndexSnapshot snapshot,
        string backupDirectoryPath,
        IndexBackupOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ThrowIfClosingOrDisposed();
        PlatformFileSystem.ThrowIfBrowser("Index backup");
        return SnapshotManager.BackupSnapshot(snapshot, backupDirectoryPath, _directory.DirectoryPath, options, cancellationToken);
    }

    public void Dispose()
    {
        lock (_disposeLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            // Closing begins once. A timed-out drain deliberately remains Closing:
            // a later Dispose can finish teardown after live operations exit.
            if (Interlocked.Exchange(ref _closing, 1) == 0)
            {
                _shutdownCts.Cancel();
                // Stops forced merges and imports too, which the drain below waits for.
                _mergeCts.Cancel();
                CompleteAsyncWrites();
            }

            // A timed-out drain leaves every owned synchronisation primitive intact.
            // Live operations can therefore unwind safely after Dispose reports failure.
            DrainIndexingOperations(DisposeTimeout);
            // An idle consumer still owns the channel and its wake handle. A
            // failed join must leave Closing retryable and retain the write lock.
            Exception? failure = WaitForAsyncWriteConsumer();
            try
            {
                // Drain any pending detached flushes and publish their segments.
                lock (_writeLock)
                    DwptManager.WaitForPendingFlushes(this);
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }
            finally
            {
                DisposeResources(ref failure);
                Volatile.Write(ref _disposed, 1);
            }

            if (failure is not null)
                ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private void ThrowIfClosingOrDisposed()
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _closing) != 0 || Volatile.Read(ref _disposed) != 0,
            this);
        _config.ValidatePlatform();
    }

    private void DrainIndexingOperations(TimeSpan timeout)
    {
        if (!_indexingOperations.BeginDisposeAndWait(timeout))
        {
            throw new TimeoutException(
                $"IndexWriter.Dispose timed out after {timeout.TotalSeconds:0.###} seconds; " +
                $"state=Closing, activeOperations={_indexingOperations.ActiveCount}, " +
                $"queuedCommands={GetQueuedAsyncWriteCount()}, consumer={GetAsyncConsumerState()}.");
        }
    }

    private void DisposeResources(ref Exception? failure)
    {
        CaptureDisposeFailure(ref failure, _mergeCts.Cancel, "dispose-cancel-merges");
        // Cascading merges add tasks after the last scheduling commit, so wait for every task
        // added before cancellation rather than the last scheduled batch.
        while (true)
        {
            Task[] running;
            lock (_mergeLock)
                running = _mergeTasks.Where(static task => !task.IsCompleted).ToArray();
            if (running.Length == 0)
                break;
            try { Task.WaitAll(running, CancellationToken.None); }
            catch (AggregateException) { /* Expected: merge task cancelled during shutdown */ }
            catch (ObjectDisposedException) { /* CTS already disposed */ }
            catch (TaskSchedulerException) { /* Task was rejected by scheduler during shutdown */ }
        }
        CaptureDisposeFailure(ref failure, _mergeCts.Dispose, "dispose-merge-cancellation");
        // A prepared commit that was never committed is abandoned, as if Rollback() had been called.
        CaptureDisposeFailure(ref failure, () =>
        {
            lock (_commitLock)
            lock (_writeLock)
                CommitManager.RollbackPrepared(this);
        }, "dispose-rollback-prepared");
        CaptureDisposeFailure(ref failure, () => CommitManager.DiscardUnpublishedMergeOutput(this),
            "dispose-unpublished-merge-output");

        CaptureDisposeFailure(ref failure, () => _asyncWriteAvailable?.Dispose(), "dispose-async-write-wake");

        CaptureDisposeFailure(ref failure, () => DwptManager.DisposeDwptPool(this), "dispose-dwpt-pool");

        CaptureDisposeFailure(ref failure, () => _backpressureSemaphore?.Dispose(), "dispose-backpressure");
        CaptureDisposeFailure(ref failure, () => _blockAdmissionGate?.Dispose(), "dispose-block-admission-gate");
        CaptureDisposeFailure(ref failure, _shutdownCts.Dispose, "dispose-shutdown-cancellation");
        CaptureDisposeFailure(ref failure, () =>
        {
            FileOpenRetry.ReleaseWriteLock(_writeLockFile, Path.Combine(_directory.DirectoryPath, "write.lock"));
            Volatile.Write(ref _writeLockReleased, 1);
        }, "dispose-write-lock-handle");
    }

    private static void CaptureDisposeFailure(ref Exception? failure, Action action, string operation)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            if (failure is null)
                failure = ex;
            else
                Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, operation);
        }
    }

    internal void EnterIndexingOperation()
    {
        _config.ValidatePlatform();
        try
        {
            _indexingOperations.Enter(this);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(IndexWriter),
                "The writer is shutting down. No new indexing operations are accepted.");
        }

        if (Volatile.Read(ref _closing) == 0 && Volatile.Read(ref _indexingFailed) == 0)
            return;

        _indexingOperations.ExitOperation();
        if (Volatile.Read(ref _closing) != 0)
            throw new ObjectDisposedException(nameof(IndexWriter),
                "The writer is shutting down. No new indexing operations are accepted.");
        throw CreateIndexingFailureException();
    }

    internal void ExitIndexingOperation()
    {
        _indexingOperations.ExitOperation();
    }

    internal bool TryOwnFailureReconciliation()
        => Interlocked.CompareExchange(ref _failureReconciliationOwner, 1, 0) == 0;

    internal void MarkIndexingFailed(Exception? failure = null)
    {
        if (failure is not null)
            Interlocked.CompareExchange(ref _indexingFailure, failure, null);
        Volatile.Write(ref _indexingFailed, 1);
    }

    internal bool HasIndexingFailed => Volatile.Read(ref _indexingFailed) != 0;

    internal void ThrowIfIndexingFailed()
    {
        if (Volatile.Read(ref _indexingFailed) != 0)
            throw CreateIndexingFailureException();
    }

    /// <summary>
    /// Commit-like barriers surface the causal asynchronous flush failure rather
    /// than replacing it with the generic poisoned-writer admission exception.
    /// </summary>
    internal void ThrowIfIndexingFailedWithCause()
    {
        if (Volatile.Read(ref _indexingFailed) == 0)
            return;

        var failure = Volatile.Read(ref _indexingFailure);
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        throw CreateIndexingFailureException();
    }

    private InvalidOperationException CreateIndexingFailureException()
        => new(
            "The writer is unusable after an unrecoverable failure. Dispose the writer and reopen from the last commit.",
            Volatile.Read(ref _indexingFailure));

    /// <summary>
    /// Per-document check, so it reads counters without locking: the committed segment count (an
    /// atomic read of the list size, which may lag one mutation), the published pending flush count
    /// and the bytes of segments reserved by running merges.
    /// </summary>
    internal bool ShouldThrottleForMerge()
    {
        if (_config.MergeThrottleSegments > 0 &&
            _committedSegments.Count + _flushCoordinator.PendingCountUnlocked >= _config.MergeThrottleSegments)
            return true;

        return _config.MaxPendingMergeBytes > 0 &&
            Interlocked.Read(ref ReservedMergeBytes) >= _config.MaxPendingMergeBytes;
    }

    /// <summary>
    /// Waits until a commit or refresh has written its documents when enough later ones wait behind them. The caller must
    /// not hold the write lock, or updates that still have room in a buffer would wait too.
    /// </summary>
    internal void ThrottleForCut()
    {
        if (_flushCoordinator.HoldsEnough)
            _flushCoordinator.WaitForHeld();
    }

    /// <summary>
    /// Waits for a running merge when the segment or merge byte limit is reached. The caller must not hold the write
    /// lock, which the merge needs to finish.
    /// </summary>
    internal void ThrottleForMerge()
    {
        System.Diagnostics.Debug.Assert(!_writeLock.IsHeldByCurrentThread, "Waiting for a merge while holding the write lock stops the merge.");
        ThrottleForCut();
        if (!ShouldThrottleForMerge())
            return;

        // Detached batches are not visible to the merge policy until their
        // physical work has completed and ordered publication has run. This
        // throttle is intentionally the producer-side barrier which makes the
        // configured segment ceiling effective rather than merely advisory.
        // Most of the wait is over before the write lock is taken, so deletes go on.
        _flushCoordinator.WaitForHeld();
        lock (_writeLock)
            DwptManager.WaitForPendingFlushes(this);

        MergeScheduler.ScheduleBackgroundMerge(this);
        var task = _mergeTask;
        if (task is not null)
        {
            // Closing the writer cancels the merge, so this wait ends then too.
            try { task.Wait(CancellationToken.None); }
            catch (AggregateException) { MarkIndexingFailed(); }
        }
    }

    private long ComputeEstimatedRamBytes()
    {
        long bytes = Volatile.Read(ref _activeDwptBytes);
        _config.Metrics.RecordWriterMemory(bytes, Volatile.Read(ref _pendingFlushBytes), _deleteQueue.Count * 96L);
        return bytes;
    }
}
