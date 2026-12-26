using Rowles.LeanCorpus.Annotations;
using System.Threading.Channels;
using System.Runtime.ExceptionServices;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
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
    private readonly HashSet<string> _documentVectorFields = new(StringComparer.Ordinal);

    #region Commit state

    private long _nextSequenceNumber;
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
    private readonly Lock _mergeIoLock = new();

    #endregion

    // Snapshot state
    private readonly List<IndexSnapshot> _heldSnapshots = [];

    // DWPT state
    private DocumentsWriterPerThread[]? _dwptPool;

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

    /// <summary>The next flush sequence number when <see cref="IndexWriterConfig.TrackSequenceNumbers"/> is enabled.</summary>
    [RemoveIn("5.0.0")]
    [Obsolete("Sequence ranges record flush order, not admission order, and nothing reads them. They will be removed in 5.0; see ADR061.")]
    public long NextSequenceNumber => Volatile.Read(ref _nextSequenceNumber);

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

            SegmentMerger.ValidateMergeSources(
                sourceDirectory, sourceSegments, _config.CodecCatalog, _config.VectorQuantisation);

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

            lock (_writeLock)
            {
                AnalysisIdentities.EnsureImport(recovery.FieldAnalysisIdentities, sourceSegments);

                // Reject incompatible imports before flushing. Do not hold the registry
                // lock while waiting for DWPTs: admission acquires it from inside a DWPT.
                lock (_vectorDimensionLock)
                    EnsureImportedVectorDimensionsMatch(incomingDimensions);

                DwptManager.FlushDwptPool(this);
                DwptManager.WaitForPendingFlushes(this);

                lock (_vectorDimensionLock)
                {
                    // Admission may have registered a field during the flush barrier.
                    EnsureImportedVectorDimensionsMatch(incomingDimensions);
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
                        AnalysisIdentities.RecordImport(recovery.FieldAnalysisIdentities);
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
            lock (_mergeIoLock)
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
            lock (_mergeIoLock)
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

    private Exception? WaitForAsyncWriteConsumer()
    {
        Task? consumer;
        lock (_asyncWriteLock)
            consumer = _asyncWriteConsumer;

        if (consumer is null)
            return null;

        bool stopped;
        try
        {
            stopped = consumer.Wait(DisposeTimeout, CancellationToken.None);
        }
        catch (AggregateException ex) when (consumer.IsCompleted)
        {
            // The consumer has relinquished its resources even when faulted.
            // Shutdown must still release the writer's exclusive file lock.
            return ex;
        }
        if (!stopped)
        {
            throw new TimeoutException(
                $"IndexWriter.Dispose timed out after {DisposeTimeout.TotalSeconds:0.###} seconds " +
                "waiting for the asynchronous write consumer to stop; " +
                $"state=Closing, activeOperations={_indexingOperations.ActiveCount}, " +
                $"queuedCommands={GetQueuedAsyncWriteCount()}, consumer={GetAsyncConsumerState()}, " +
                $"channelCompleted={_asyncWriteChannel?.Reader.Completion.IsCompleted}.");
        }
        return null;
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

    internal void ValidateDocument(LeanDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        VectorCodecFiles.EnsureCanCreate(_config.VectorQuantisation);
        _config.Schema?.Validate(doc);
        ValidateAnalysisIdentities(doc);
    }

    /// <summary>
    /// Rejects a document before any mutation when one of its analysed fields would change analysis
    /// identity (ADR051), so the rejection leaves the writer usable.
    /// </summary>
    private void ValidateAnalysisIdentities(LeanDocument doc)
    {
        var fields = doc.Fields;
        for (int i = 0; i < fields.Count; i++)
        {
            if (fields[i] is TextField text)
                AnalysisIdentities.EnsureField(text.Name);
        }
    }

    internal void ValidateDocuments(IReadOnlyList<LeanDocument> documents)
    {
        VectorCodecFiles.EnsureCanCreate(_config.VectorQuantisation);
        if (_config.Schema is not { } schema)
        {
            for (int i = 0; i < documents.Count; i++)
            {
                ArgumentNullException.ThrowIfNull(documents[i]);
                ValidateAnalysisIdentities(documents[i]);
            }
            return;
        }

        for (int i = 0; i < documents.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(documents[i]);
            schema.Validate(documents[i]);
            ValidateAnalysisIdentities(documents[i]);
        }
    }

    /// <summary>
    /// Reserves vector dimensions only after DWPT-local token preflight has succeeded.
    /// The complete document or block is checked before a new field dimension is recorded.
    /// </summary>
    internal void ValidateVectorDimensions(LeanDocument document)
    {
        string? fieldName = null;
        int dimension = 0;
        Dictionary<string, int>? incoming = null;
        foreach (var field in document.Fields)
        {
            if (field is not VectorField vector)
                continue;
            VectorField.EnsureFinite(vector.Value.Span);
            if (fieldName is null)
            {
                fieldName = vector.Name;
                dimension = vector.Value.Length;
                continue;
            }

            incoming ??= new Dictionary<string, int>(StringComparer.Ordinal) { [fieldName] = dimension };
            if (incoming.TryGetValue(vector.Name, out int existing) && existing != vector.Value.Length)
                throw new ArgumentException($"Vector field '{vector.Name}' has inconsistent dimensions within one document.", nameof(document));
            incoming[vector.Name] = vector.Value.Length;
        }
        if (fieldName is null)
            return;
        ValidateIncomingVectorDimensions(incoming ?? new Dictionary<string, int>(1, StringComparer.Ordinal) { [fieldName] = dimension });
    }

    internal void ValidateVectorDimensions(IEnumerable<LeanDocument> documents)
    {
        Dictionary<string, int>? incoming = null;
        foreach (var document in documents)
        {
            foreach (var field in document.Fields)
            {
                if (field is not VectorField vector)
                    continue;
                VectorField.EnsureFinite(vector.Value.Span);
                incoming ??= new Dictionary<string, int>(StringComparer.Ordinal);
                if (incoming.TryGetValue(vector.Name, out int existing) && existing != vector.Value.Length)
                    throw new ArgumentException($"Vector field '{vector.Name}' has inconsistent dimensions within one admission batch.", nameof(documents));
                incoming[vector.Name] = vector.Value.Length;
            }
        }
        if (incoming is not null)
            ValidateIncomingVectorDimensions(incoming);
    }

    private void ValidateIncomingVectorDimensions(Dictionary<string, int> incoming)
    {
        VectorCodecFiles.EnsureCanCreate(_config.VectorQuantisation);

        lock (_vectorDimensionLock)
        {
            EnsureVectorDimensionsMatch(incoming);
            foreach (var (fieldName, dimension) in incoming)
            {
                _vectorDimensions.TryAdd(fieldName, dimension);
                _documentVectorFields.Add(fieldName);
            }
        }
    }

    /// <summary>
    /// Forgets the vector fields that only a rolled-back import had. A field that any document used stays, because that
    /// document can still be buffered. Call after the segments were rolled back.
    /// </summary>
    internal void ReleaseRolledBackVectorDimensions()
    {
        lock (_vectorDimensionLock)
        {
            var used = _committedSegments
                .SelectMany(static segment => segment.VectorFields, static (_, field) => field.FieldName)
                .Concat(_documentVectorFields)
                .ToHashSet(StringComparer.Ordinal);
            foreach (string field in _vectorDimensions.Keys.Where(field => !used.Contains(field)).ToList())
                _vectorDimensions.Remove(field);
        }
    }

    private void EnsureImportedVectorDimensionsMatch(Dictionary<string, int> incoming)
    {
        EnsureVectorDimensionsMatch(incoming);
        foreach (var segment in _committedSegments)
        {
            foreach (var field in segment.VectorFields)
            {
                if (incoming.TryGetValue(field.FieldName, out int dimension) && dimension != field.Dimension)
                    throw new ArgumentException($"Imported vector field '{field.FieldName}' conflicts with an existing segment's dimension {field.Dimension}.");
            }
        }
    }

    private void EnsureVectorDimensionsMatch(Dictionary<string, int> incoming)
    {
        foreach (var (fieldName, dimension) in incoming)
        {
            if (_vectorDimensions.TryGetValue(fieldName, out int existingDimension) && existingDimension != dimension)
                throw new ArgumentException($"Vector field '{fieldName}' has dimension {dimension}, but the index requires {existingDimension}.");
        }
    }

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
    /// Waits for a running merge when the segment or merge byte limit is reached. The caller must not hold the write
    /// lock, which the merge needs to finish.
    /// </summary>
    internal void ThrottleForMerge()
    {
        System.Diagnostics.Debug.Assert(!_writeLock.IsHeldByCurrentThread, "Waiting for a merge while holding the write lock stops the merge.");
        if (!ShouldThrottleForMerge())
            return;

        // Detached batches are not visible to the merge policy until their
        // physical work has completed and ordered publication has run. This
        // throttle is intentionally the producer-side barrier which makes the
        // configured segment ceiling effective rather than merely advisory.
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

    #endregion

    #region Async write channel types and consumer

    private enum AsyncWriteKind { Single, Batch, ConcurrentBatch, Block }
    private readonly record struct AsyncWriteCommand(
        object Payload, AsyncWriteKind Kind, TaskCompletionSource Tcs)
    {
        /// <summary>Admission request timestamp, or zero when async indexing diagnostics are disabled.</summary>
        public long RequestedTimestamp { get; init; }

        public int DocumentCount => Kind == AsyncWriteKind.Single ? 1 : ((IReadOnlyList<LeanDocument>)Payload).Count;
    }

    private Channel<AsyncWriteCommand> EnsureAsyncWriteChannel()
    {
        lock (_asyncWriteLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _closing) != 0)
                throw new ObjectDisposedException(nameof(IndexWriter), "The writer is shutting down.");

            if (_asyncWriteChannel is not null)
                return _asyncWriteChannel;

            int channelCapacity = _config.MaxQueuedDocs > 0 ? _config.MaxQueuedDocs : 4096;
            var channel = Channel.CreateBounded<AsyncWriteCommand>(new BoundedChannelOptions(channelCapacity)
            {
                SingleWriter = false, SingleReader = true, FullMode = BoundedChannelFullMode.Wait
            });
            _asyncWriteChannel = channel;
            _asyncWriteAvailable = new AutoResetEvent(false);
            _asyncWriteConsumer = Task.Factory.StartNew(
                RunAsyncWriteLoop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            return channel;
        }
    }

    private void CompleteAsyncWrites()
    {
        lock (_asyncWriteLock)
        {
            _asyncWriteChannel?.Writer.TryComplete();
            _asyncWriteAvailable?.Set();
        }
    }

    private async ValueTask EnqueueAsyncWrite(AsyncWriteCommand command, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsBrowser())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A streaming source can suspend between entering the operation and admitting a batch.
            _config.ValidatePlatform();
            if (AsyncIndexingDiagnostics.IsEnabled)
            {
                command = command with { RequestedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() };
                AsyncIndexingDiagnostics.RecordAdmission(command.DocumentCount);
                AsyncIndexingDiagnostics.RecordDequeued(command.RequestedTimestamp, command.DocumentCount);
            }
            try
            {
                NotifySyncPoint(WriterSyncPoint.AsyncCommandAdmitted, command.DocumentCount);
                ProcessAsyncWriteCommand(command);
                command.Tcs.TrySetResult();
            }
            catch (Exception error) { command.Tcs.TrySetException(error); }
            finally { AsyncIndexingDiagnostics.RecordCompleted(command.RequestedTimestamp); }
            return;
        }
        try
        {
            var writer = EnsureAsyncWriteChannel().Writer;
            if (!AsyncIndexingDiagnostics.IsEnabled)
            {
                await writer.WriteAsync(command, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                command = command with { RequestedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() };
                var write = writer.WriteAsync(command, cancellationToken);
                if (write.IsCompleted)
                {
                    write.GetAwaiter().GetResult();
                }
                else
                {
                    AsyncIndexingDiagnostics.RecordProducerWaitStarted();
                    try
                    {
                        await write.ConfigureAwait(false);
                    }
                    finally
                    {
                        AsyncIndexingDiagnostics.RecordProducerWaitEnded();
                    }
                }
                AsyncIndexingDiagnostics.RecordAdmission(command.DocumentCount);
            }
            NotifySyncPoint(WriterSyncPoint.AsyncCommandAdmitted, command.DocumentCount);
            Interlocked.Increment(ref _queuedAsyncWrites);
            _asyncWriteAvailable!.Set();
        }
        catch (ChannelClosedException) when (IsClosing)
        {
            throw new ObjectDisposedException(nameof(IndexWriter), "The writer is shutting down.");
        }
    }

    private void RunAsyncWriteLoop()
    {
        Channel<AsyncWriteCommand> channel;
        lock (_asyncWriteLock)
            channel = _asyncWriteChannel ?? throw new InvalidOperationException("Async write channel was not initialised.");

        var reader = channel.Reader;
        // This dedicated thread must be able to wake without a ThreadPool
        // continuation completing a ValueTask-to-Task bridge. Producers retain
        // asynchronous bounded-channel admission and command completion.
        while (true)
        {
            while (reader.TryRead(out var cmd))
            {
                Interlocked.Decrement(ref _queuedAsyncWrites);
                if (Volatile.Read(ref _closing) != 0 || Volatile.Read(ref _disposed) != 0)
                {
                    cmd.Tcs.TrySetException(new ObjectDisposedException(nameof(IndexWriter)));
                    continue;
                }
                AsyncIndexingDiagnostics.RecordDequeued(cmd.RequestedTimestamp, cmd.DocumentCount);
                try
                {
                    ProcessAsyncWriteCommand(cmd);
                    AsyncIndexingDiagnostics.RecordCompleted(cmd.RequestedTimestamp);
                    cmd.Tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    AsyncIndexingDiagnostics.RecordCompleted(cmd.RequestedTimestamp);
                    cmd.Tcs.TrySetException(ex);
                }
            }
            if (reader.Completion.IsCompleted)
                break;
            _asyncWriteAvailable!.WaitOne();
        }
        _beforeAsyncConsumerExit?.Invoke();
    }

    private int GetQueuedAsyncWriteCount() => Math.Max(0, Volatile.Read(ref _queuedAsyncWrites));

    private string GetAsyncConsumerState()
    {
        lock (_asyncWriteLock)
            return _asyncWriteConsumer is null ? "not-started" : _asyncWriteConsumer.Status.ToString();
    }

    private void ProcessAsyncWriteCommand(AsyncWriteCommand cmd)
    {
        if (Volatile.Read(ref _closing) != 0 || Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(IndexWriter));
        switch (cmd.Kind)
        {
            case AsyncWriteKind.Single:
                AddDocument((LeanDocument)cmd.Payload);
                break;
            case AsyncWriteKind.Batch:
                AddDocuments((IReadOnlyList<LeanDocument>)cmd.Payload);
                break;
            case AsyncWriteKind.ConcurrentBatch:
                DwptManager.AddDocumentsConcurrentOperationOwned(this, (IReadOnlyList<LeanDocument>)cmd.Payload);
                break;
            case AsyncWriteKind.Block:
                AddDocumentBlock((IReadOnlyList<LeanDocument>)cmd.Payload);
                break;
        }
    }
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

    #endregion

    #region Internal accessors for mutable scalars (managers need ref access)

    internal ref long NextSequenceNumberMut => ref _nextSequenceNumber;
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
    internal DocumentsWriterPerThread[]? DwptPool { get => _dwptPool; set => _dwptPool = value; }
    internal SemaphoreSlim? BackpressureSemaphore => _backpressureSemaphore;

    /// <summary>
    /// Serialises multi-permit acquisition for document blocks. Without it, concurrent blocks
    /// can each hold part of the admission permits while none can complete (#166).
    /// </summary>
    internal SemaphoreSlim? BlockAdmissionGate => _blockAdmissionGate;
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

    #endregion
}
