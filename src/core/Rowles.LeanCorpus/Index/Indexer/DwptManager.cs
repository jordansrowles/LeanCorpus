using System.Diagnostics;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Manages the DocumentsWriterPerThread pool and concurrent indexing paths.
/// All methods are static and operate via a single <see cref="IndexWriter"/> parameter.
/// </summary>
internal static class DwptManager
{
    public static void InitialiseDwptPool(IndexWriter writer)
    {
        if (writer.DwptPool is not null)
            return;

        writer.DwptPool = new DocumentsWriterPerThread[writer.ResolvedIndexingConcurrency];
        for (int i = 0; i < writer.ResolvedIndexingConcurrency; i++)
        {
            var dwpt = CreateThreadLocalDocumentWriter(writer.DefaultAnalyser, writer.Config, writer.FieldUsages);
            dwpt.SequenceSource = writer.AdmissionSequence;
            dwpt.StoredFieldNumbering = writer.StoredFieldNumbering;
            writer.DwptPool[i] = dwpt;
            Interlocked.Add(ref writer.ActiveDwptBytes, dwpt.EstimatedRamBytes);
        }
    }

    public static void AddDocument(IndexWriter writer, LeanDocument doc)
    {
        writer.EnterIndexingOperation();
        try { AddDocumentCore(writer, doc, abortOnFatalFailure: true, out _); }
        finally { writer.ExitIndexingOperation(); }
    }

    /// <summary>
    /// Adds a document that replaces others. <paramref name="queueDelete"/> runs once the document is in the buffer and
    /// just before it is counted, so one that is refused or fails deletes nothing. The caller holds
    /// <see cref="IndexWriter.WriteLock"/>, so no commit can come between the delete and the document, and a later
    /// failure is recorded before a waiting commit can go on.
    /// </summary>
    internal static void ReplaceDocument(IndexWriter writer, LeanDocument doc, Action queueDelete)
    {
        Debug.Assert(writer.WriteLock.IsHeldByCurrentThread, "ReplaceDocument requires the caller to hold writer.WriteLock.");
        AddDocumentCore(writer, doc, abortOnFatalFailure: true, out _, queueDelete);
    }

    internal static void ValidateDocumentBatch(IndexWriter writer, IReadOnlyList<LeanDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        if (documents.Count == 0)
            return;

        var pool = writer.DwptPool ?? throw new InvalidOperationException("DWPT pool is not initialised.");
        var dwpt = EnterDwpt(pool);
        try
        {
            // The documents are added one at a time, so they need not fit one buffer.
            foreach (LeanDocument document in documents)
                dwpt.ValidateDocument(document);
        }
        finally
        {
            Monitor.Exit(dwpt);
        }
    }

    private static void AddDocumentCore(
        IndexWriter writer,
        LeanDocument doc,
        bool abortOnFatalFailure,
        out bool mutationStarted,
        Action? beforeAdmission = null)
    {
        bool acquired = false;
        mutationStarted = false;
        DocumentsWriterPerThread? failedIn = null;
        try
        {
            writer.ValidateDocument(doc);
            BackpressureController.AcquireBackpressureSlot(writer);
            acquired = writer.BackpressureSemaphore is not null;
            if (acquired)
                Interlocked.Increment(ref writer.SemaphoreSlotsHeld);

            var pool = writer.DwptPool ?? throw new InvalidOperationException(
                "DWPT pool is not initialised.");

            var dwpt = EnterDwpt(pool);
            long observedDwptBytes;
            int observedDocCount;
            int docsBefore = 0;
            try
            {
                writer.ThrowIfIndexingFailed();
                dwpt.ValidateDocument(doc);
                bool holdsSpatialKinds = FlushOtherSpatialKind(writer, dwpt, doc);
                long beforePreparation = dwpt.EstimatedRamBytes;
                PreparedSpatialDocument? preparedSpatialShapes = dwpt.PrepareSpatialShapes(doc);
                long withPreparation = dwpt.EstimatedRamBytes;
                Interlocked.Add(ref writer.ActiveDwptBytes, withPreparation - beforePreparation);
                try
                {
                    writer.Config.Metrics.RecordWriterMemory(
                        Volatile.Read(ref writer.ActiveDwptBytes),
                        Volatile.Read(ref writer.PendingFlushBytes),
                        writer.DeleteQueue.Count * 96L);
                    writer.ReserveFieldShapes(doc, holdsSpatialKinds);
                    docsBefore = dwpt.DocCount;
                    mutationStarted = true;
                    dwpt.AddPrevalidatedDocument(doc, preparedSpatialShapes, beforeAdmission);
                }
                catch when (mutationStarted && dwpt.LastFailureContained)
                {
                    mutationStarted = false;
                    ReleaseFailedDocuments(writer, dwpt, docsBefore, acquired ? 1 : 0);
                    acquired = false;
                    failedIn = dwpt;
                    throw;
                }
                catch (Exception ex) when (mutationStarted)
                {
                    // Before the buffer is released, or a waiting commit could publish what is left in it. In a
                    // batch, the failure to report is chosen once every document has settled.
                    writer.MarkIndexingFailed(abortOnFatalFailure ? ex : null);
                    throw;
                }
                finally
                {
                    preparedSpatialShapes?.Dispose();
                    Interlocked.Add(ref writer.ActiveDwptBytes, dwpt.EstimatedRamBytes - withPreparation);
                }
                observedDwptBytes = dwpt.EstimatedRamBytes;
                observedDocCount = dwpt.DocCount;
            }
            finally
            {
                Monitor.Exit(dwpt);
            }

            EvaluateAutomaticFlush(writer, dwpt, observedDwptBytes, observedDocCount);

            // A merge needs the write lock to finish, so a caller that holds the lock waits after releasing it.
            if (!writer.WriteLock.IsHeldByCurrentThread)
                writer.ThrottleForMerge();
        }
        catch (Exception ex)
        {
            if (abortOnFatalFailure && mutationStarted)
            {
                writer.MarkIndexingFailed(ex);
                ReconcileFatalFailure(writer);
            }
            else if (acquired)
                ReleaseBackpressure(writer, 1);
            else if (failedIn is not null)
                FlushAfterFailedDocuments(writer, failedIn);
            throw;
        }
    }

    public static void AddDocumentBlock(IndexWriter writer, IReadOnlyList<LeanDocument> block)
    {
        writer.EnterIndexingOperation();
        int acquired = 0;
        bool addedToHeldSlots = false;
        bool mutationStarted = false;
        DocumentsWriterPerThread? failedIn = null;
        try
        {
            ArgumentNullException.ThrowIfNull(block);
            if (block.Count < 2)
                throw new ArgumentException("A document block requires at least one child and one parent document.", nameof(block));
            if (writer.Config.IndexSort is not null)
                throw new NotSupportedException(
                    "Document blocks cannot be indexed when IndexSort is configured because physical document sorting would break child-parent adjacency.");
            writer.ValidateDocuments(block);
            if (writer.BackpressureSemaphore is not null && block.Count > writer.Config.MaxQueuedDocs)
                throw new InvalidOperationException(
                    $"Document block contains {block.Count} documents, which exceeds MaxQueuedDocs ({writer.Config.MaxQueuedDocs}).");

            if (writer.BackpressureSemaphore is not null)
            {
                // One block at a time may hold a partial permit set. Otherwise concurrent blocks
                // can exhaust the permits between them with nothing buffered to flush (#166).
                BackpressureController.EnterBlockAdmission(writer);
                try
                {
                    for (int i = 0; i < block.Count; i++)
                    {
                        BackpressureController.AcquireBackpressureSlot(writer);
                        acquired++;
                        writer.NotifySyncPoint(WriterSyncPoint.AdmissionPermitAcquired);
                    }
                    Interlocked.Add(ref writer.SemaphoreSlotsHeld, acquired);
                    addedToHeldSlots = true;
                }
                finally
                {
                    BackpressureController.ExitBlockAdmission(writer);
                }
            }

            var pool = writer.DwptPool!;
            var dwpt = EnterDwpt(pool);
            long observedDwptBytes;
            int observedDocCount;
            int docsBefore = 0;
            try
            {
                writer.ThrowIfIndexingFailed();
                dwpt.ValidateDocumentBlock(block);
                foreach (LeanDocument document in block)
                    FlushOtherSpatialKind(writer, dwpt, document);
                long beforePreparation = dwpt.EstimatedRamBytes;
                PreparedSpatialDocument?[] preparedSpatialShapes = dwpt.PrepareSpatialShapes(block);
                long withPreparation = dwpt.EstimatedRamBytes;
                Interlocked.Add(ref writer.ActiveDwptBytes, withPreparation - beforePreparation);
                try
                {
                    writer.Config.Metrics.RecordWriterMemory(
                        Volatile.Read(ref writer.ActiveDwptBytes),
                        Volatile.Read(ref writer.PendingFlushBytes),
                        writer.DeleteQueue.Count * 96L);
                    writer.ReserveFieldShapes(block);
                    docsBefore = dwpt.DocCount;
                    mutationStarted = true;
                    dwpt.AddPrevalidatedDocumentBlock(block, preparedSpatialShapes);
                }
                catch when (mutationStarted && dwpt.LastFailureContained)
                {
                    mutationStarted = false;
                    ReleaseFailedDocuments(writer, dwpt, docsBefore, acquired);
                    acquired = 0;
                    failedIn = dwpt;
                    throw;
                }
                catch (Exception ex) when (mutationStarted)
                {
                    // Before the buffer is released, or a waiting commit could publish the children in it.
                    writer.MarkIndexingFailed(ex);
                    throw;
                }
                finally
                {
                    foreach (PreparedSpatialDocument? prepared in preparedSpatialShapes)
                        prepared?.Dispose();
                    Interlocked.Add(ref writer.ActiveDwptBytes, dwpt.EstimatedRamBytes - withPreparation);
                }
                observedDwptBytes = dwpt.EstimatedRamBytes;
                observedDocCount = dwpt.DocCount;
            }
            finally
            {
                Monitor.Exit(dwpt);
            }
            EvaluateAutomaticFlush(writer, dwpt, observedDwptBytes, observedDocCount);
            writer.ThrottleForCut();
        }
        catch (Exception ex)
        {
            if (mutationStarted)
            {
                writer.MarkIndexingFailed(ex);
                ReconcileFatalFailure(writer);
            }
            else
            {
                BackpressureController.ReleaseFailedBackpressureSlots(writer, acquired, addedToHeldSlots);
                if (failedIn is not null)
                    FlushAfterFailedDocuments(writer, failedIn);
            }
            throw;
        }
        finally
        {
            writer.ExitIndexingOperation();
        }
    }

    public static void AddDocumentsConcurrent(IndexWriter writer, IReadOnlyList<LeanDocument> documents)
    {
        writer.EnterIndexingOperation();
        try { AddDocumentsConcurrentOperationOwned(writer, documents); }
        finally { writer.ExitIndexingOperation(); }
    }

    internal static void AddDocumentsConcurrentOperationOwned(IndexWriter writer, IReadOnlyList<LeanDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        if (documents.Count == 0) return;

        if (OperatingSystem.IsBrowser())
        {
            foreach (var document in documents)
                AddDocumentCore(writer, document, abortOnFatalFailure: true, out _);
            return;
        }

        var failureLock = new Lock();
        (int Index, Exception Error)? fatalFailure = null;
        (int Index, Exception Error)? rejection = null;
        Parallel.For(0, documents.Count,
            new ParallelOptions { MaxDegreeOfParallelism = writer.ResolvedIndexingConcurrency },
            (i, loopState) =>
            {
                if (loopState.LowestBreakIteration is long lowestFailure && i > lowestFailure)
                    return;
                bool mutationStarted = false;
                try
                {
                    AddDocumentCore(writer, documents[i], abortOnFatalFailure: false, out mutationStarted);
                }
                catch (Exception ex) when (!mutationStarted)
                {
                    lock (failureLock)
                    {
                        if (rejection is null || i < rejection.Value.Index)
                            rejection = (i, ex);
                    }
                    loopState.Break();
                }
                catch (Exception ex)
                {
                    lock (failureLock)
                    {
                        if (fatalFailure is null || i < fatalFailure.Value.Index)
                            fatalFailure = (i, ex);

                        // Close admission before the parallel loop unwinds. Of the documents already
                        // started, the lowest-index failure is selected below once each has settled.
                        writer.MarkIndexingFailed();
                    }
                    // Break lets lower document indexes that have started complete. One that had not
                    // started is turned away, so it cannot become the reported failure.
                    loopState.Break();
                }
            });

        if (fatalFailure is { } fatal)
        {
            writer.MarkIndexingFailed(fatal.Error);
            ReconcileFatalFailure(writer);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fatal.Error).Throw();
        }
        if (rejection is { } rejected)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(rejected.Error).Throw();
    }

    /// <summary>
    /// Drains all pending detached flushes and publishes their segments.
    /// Caller must hold <see cref="IndexWriter.WriteLock"/>.
    /// </summary>
    internal static void WaitForPendingFlushes(IndexWriter writer)
    {
        Debug.Assert(writer.WriteLock.IsHeldByCurrentThread, "WaitForPendingFlushes requires the caller to hold writer.WriteLock.");
        writer.FlushCoordinator.DrainAndPublish();
        writer.SpatialKinds.EndFullFlush();
    }

    /// <summary>
    /// Flushes every non-empty DWPT in the pool into committed segments.
    /// Caller must hold <see cref="IndexWriter.WriteLock"/>.
    /// </summary>
    public static void FlushDwptPool(IndexWriter writer)
    {
        Debug.Assert(writer.WriteLock.IsHeldByCurrentThread, "FlushDwptPool requires the caller to hold writer.WriteLock.");
        var pool = writer.DwptPool;
        if (pool == null) return;

        writer.SpatialKinds.BeginFullFlush();
        foreach (var dwpt in pool)
        {
            lock (dwpt)
            {
                if (dwpt.DocCount == 0) continue;

                // A failure is recorded under the monitor, so a buffer that holds part of a document or block is seen here.
                writer.ThrowIfIndexingFailedWithCause();
                var snapshot = DetachFlushSnapshot(writer, dwpt);
                writer.FlushCoordinator.Submit(snapshot, writer.CommitGeneration);
            }
        }
    }

    /// <summary>
    /// Gives back the admission slots that a failed document or block no longer needs. A document that stays in the
    /// buffer, even as a failed one, keeps its slot until the buffer is flushed.
    /// </summary>
    private static void ReleaseFailedDocuments(IndexWriter writer, DocumentsWriterPerThread dwpt, int docsBefore, int acquired)
        => ReleaseBackpressure(writer, docsBefore + acquired - dwpt.DocCount);

    /// <summary>
    /// Failed documents that stay in the buffer take room like any other, so they have to count towards its limits.
    /// Otherwise a run of failures would fill the memory.
    /// </summary>
    private static void FlushAfterFailedDocuments(IndexWriter writer, DocumentsWriterPerThread dwpt)
        => EvaluateAutomaticFlush(writer, dwpt, dwpt.EstimatedRamBytes, dwpt.DocCount);

    private static void ReleaseBackpressure(IndexWriter writer, int count)
    {
        if (writer.BackpressureSemaphore is null || count <= 0)
            return;
        int release = BackpressureController.TakeHeldSlots(writer, count);
        BackpressureController.ReleaseSemaphoreSlots(writer, release);
    }

    /// <summary>
    /// The sole automatic-flush policy. Blocks invoke it only after the entire block has
    /// been accepted, preserving parent-child adjacency in the detached snapshot. A DWPT is
    /// only ever detached while its monitor is held, so every DWPT selected here is at a
    /// document or block boundary.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A per-DWPT limit (<see cref="IndexWriterConfig.RamPerThreadHardLimitMB"/> or
    /// <see cref="IndexWriterConfig.MaxBufferedDocs"/>) flushes the DWPT that reached it.
    /// </para>
    /// <para>
    /// When the shared retained-memory budget is reached, the largest buffered DWPT is
    /// flushed rather than the caller's DWPT, and producers wait for flush progress. Bytes
    /// that are already pending flush cannot be released by detaching more work, so while
    /// a flush is in flight a DWPT smaller than <see cref="MinimumBudgetFlushBytes"/> is
    /// left to grow. Flushing the caller's DWPT regardless of its size made concurrent
    /// producers detach near-empty DWPTs after every wait, producing single-document
    /// segments.
    /// </para>
    /// </remarks>
    private static void EvaluateAutomaticFlush(
        IndexWriter writer,
        DocumentsWriterPerThread dwpt,
        long observedDwptBytes,
        int observedDocCount)
    {
        long activeBytes = Volatile.Read(ref writer.ActiveDwptBytes);
        long pendingBytes = Volatile.Read(ref writer.PendingFlushBytes);
        writer.Config.Metrics.RecordWriterMemory(activeBytes, pendingBytes, writer.DeleteQueue.Count * 96L);

        long hardLimit = PerThreadLimit(writer.Config);
        long budget = RetainedMemoryBudget(writer.Config);

        if (ReachesPerDwptLimit(writer.Config, hardLimit, observedDwptBytes, observedDocCount))
            DetachAtPerDwptLimit(writer, dwpt, hardLimit);
        else if (activeBytes + pendingBytes >= budget)
            FlushLargest(writer, MinimumBudgetFlushBytes(budget, writer.DwptPool?.Length ?? 1));
        else
            return;

        while (IsRetainedMemoryOverBudget(writer))
        {
            if (!writer.FlushCoordinator.WaitForPhysicalProgress())
                break;
            lock (writer.WriteLock)
                writer.FlushCoordinator.PublishCompletedPrefix();
        }
    }

    /// <summary>
    /// The most that one DWPT may buffer, whatever the settings say. Places in its buffers are 31-bit numbers, so
    /// beyond 2 GB a document could not be added. The rest is room for the document or block that crosses the limit.
    /// </summary>
    internal const long LargestPerThreadBytes = 1_945L * 1024 * 1024;

    internal static long PerThreadLimit(IndexWriterConfig config)
        => config.RamPerThreadHardLimitMB > 0
            ? Math.Min((long)(config.RamPerThreadHardLimitMB * 1024 * 1024), LargestPerThreadBytes)
            : LargestPerThreadBytes;

    private static bool ReachesPerDwptLimit(IndexWriterConfig config, long hardLimit, long bytes, int docCount)
        => bytes >= hardLimit || (config.MaxBufferedDocs > 0 && docCount >= config.MaxBufferedDocs);

    /// <summary>
    /// Smallest DWPT, in estimated bytes, that a budget-triggered flush detaches while
    /// another flush is already in flight: half of an equal share of the budget.
    /// </summary>
    internal static long MinimumBudgetFlushBytes(long budget, int poolLength)
        => budget == long.MaxValue ? long.MaxValue : budget / (2L * Math.Max(1, poolLength));

    /// <summary>
    /// Detaches a DWPT that reached a per-DWPT limit. The limit is re-checked under the
    /// DWPT's monitor: another producer may have flushed it since this producer observed
    /// the limit, and detaching the documents added since would produce a tiny segment.
    /// </summary>
    /// <summary>
    /// One segment holds one spatial kind for each field. An index that already mixes them accepts each, so the buffer
    /// is flushed before a document of the other kind. The caller holds the buffer's monitor.
    /// </summary>
    /// <returns>Whether the buffer already holds every spatial kind of the document.</returns>
    private static bool FlushOtherSpatialKind(IndexWriter writer, DocumentsWriterPerThread dwpt, LeanDocument document)
    {
        if (!dwpt.HoldsOtherSpatialKind(document, out bool holdsAll))
            return holdsAll;
        writer.EnsureSpatialKindsRecorded(document);
        writer.FlushCoordinator.Submit(DetachFlushSnapshot(writer, dwpt), writer.CommitGeneration);
        return false;
    }

    private static void DetachAtPerDwptLimit(IndexWriter writer, DocumentsWriterPerThread dwpt, long hardLimit)
    {
        lock (dwpt)
        {
            if (dwpt.DocCount == 0
                || writer.HasIndexingFailed
                || !ReachesPerDwptLimit(writer.Config, hardLimit, dwpt.EstimatedRamBytes, dwpt.DocCount))
                return;

            // Under the monitor, or a commit in between would find the documents neither here nor queued.
            writer.FlushCoordinator.Submit(DetachFlushSnapshot(writer, dwpt), writer.CommitGeneration);
        }
    }

    /// <summary>
    /// Detaches the largest non-empty DWPT. The choice is made from unlocked reads, because
    /// skipping DWPTs that are momentarily held by a producer can miss the largest one or
    /// find none at all; only the chosen DWPT is locked, and its state is re-checked there.
    /// With no flush in flight it is detached whatever its size, so a writer over budget
    /// always makes progress; otherwise it must reach <see cref="MinimumBudgetFlushBytes"/>.
    /// </summary>
    /// <summary>
    /// Admission backpressure: detaches the DWPT holding the most buffered bytes so its documents
    /// release their slots. Returns <see langword="false"/> when every DWPT is empty, which means
    /// the slots are held by producers that have not added their documents yet.
    /// </summary>
    internal static bool FlushLargestForAdmission(IndexWriter writer) => FlushLargest(writer, minimumBytesWhileFlushing: 0);

    /// <summary>
    /// Detaches the largest non-empty DWPT. While another flush is in flight, a DWPT smaller than
    /// <paramref name="minimumBytesWhileFlushing"/> is left to grow.
    /// </summary>
    private static bool FlushLargest(IndexWriter writer, long minimumBytesWhileFlushing)
    {
        var pool = writer.DwptPool;
        if (pool is null)
            return false;

        DocumentsWriterPerThread? largest = null;
        long largestBytes = 0;
        foreach (var candidate in pool)
        {
            // Racy reads are acceptable for choosing a candidate: both counters are only
            // advanced under the candidate's monitor and are re-checked below.
            long bytes = candidate.EstimatedRamBytes;
            if (Volatile.Read(ref candidate.DocCount) > 0 && (largest is null || bytes > largestBytes))
            {
                largest = candidate;
                largestBytes = bytes;
            }
        }

        if (largest is null)
            return false;

        lock (largest)
        {
            if (largest.DocCount == 0)
                return false;

            // What a failure left in the buffer must not become a segment.
            if (writer.HasIndexingFailed)
                return false;

            // Read pending bytes under the monitor rather than when the budget was first
            // observed, so producers that cross the budget together see each other's flushes.
            bool flushInFlight = Volatile.Read(ref writer.PendingFlushBytes) > 0;
            if (flushInFlight && largest.EstimatedRamBytes < minimumBytesWhileFlushing)
                return false;

            // Under the monitor, or a commit in between would find the documents neither here nor queued.
            writer.FlushCoordinator.Submit(DetachFlushSnapshot(writer, largest), writer.CommitGeneration);
        }

        return true;
    }

    private static long RetainedMemoryBudget(IndexWriterConfig config)
    {
        long sharedLimit = config.RamBufferSizeMB > 0
            ? (long)(config.RamBufferSizeMB * 1024 * 1024)
            : long.MaxValue;
        long queuedLimit = config.MaxQueuedBytes > 0 ? config.MaxQueuedBytes : long.MaxValue;
        return Math.Min(sharedLimit, queuedLimit);
    }

    private static bool IsRetainedMemoryOverBudget(IndexWriter writer)
        => Volatile.Read(ref writer.ActiveDwptBytes) + Volatile.Read(ref writer.PendingFlushBytes)
            >= RetainedMemoryBudget(writer.Config);

    private static DwptFlushSnapshot DetachFlushSnapshot(IndexWriter writer, DocumentsWriterPerThread dwpt)
    {
        var snapshot = DwptFlushSnapshot.CaptureFrom(dwpt);
        Interlocked.Add(ref writer.ActiveDwptBytes, dwpt.EstimatedRamBytes - snapshot.EstimatedBytes);
        Interlocked.Add(ref writer.PendingFlushBytes, snapshot.EstimatedBytes);
        snapshot.PendingBytesAccounted = true;
        ReleaseBackpressure(writer, snapshot.DocCount);
        return snapshot;
    }


    private static void AbortUncommittedWriterState(IndexWriter writer)
    {
        lock (writer.WriteLock)
        {
            long retainedBytes = 0;
            if (writer.DwptPool is not null)
            {
                foreach (var dwpt in writer.DwptPool)
                {
                    lock (dwpt)
                    {
                        dwpt.ClearAll();
                        retainedBytes += dwpt.EstimatedRamBytes;
                    }
                }
            }

            Interlocked.Exchange(ref writer.ActiveDwptBytes, retainedBytes);
            int release = Interlocked.Exchange(ref writer.SemaphoreSlotsHeld, 0);
            BackpressureController.ReleaseSemaphoreSlots(writer, release);
        }
    }

    internal static void ReconcileFatalFailure(IndexWriter writer)
    {
        if (!writer.TryOwnFailureReconciliation())
            return;
        AbortUncommittedWriterState(writer);
    }

    internal static void DisposeDwptPool(IndexWriter writer)
    {
        var pool = writer.DwptPool;
        if (pool is null)
            return;

        foreach (var dwpt in pool)
        {
            lock (dwpt)
                dwpt.Dispose();
        }

        writer.DwptPool = null;
        Interlocked.Exchange(ref writer.ActiveDwptBytes, 0);
    }

    /// <summary>
    /// Acquires an available DWPT before falling back to the producer's stable
    /// slot. Thread IDs are not a concurrency partition: two live thread-pool
    /// workers can share the same modulo slot while another DWPT is idle.
    /// </summary>
    private static DocumentsWriterPerThread EnterDwpt(
        DocumentsWriterPerThread[] pool)
    {
        int preferred = (int)((uint)Environment.CurrentManagedThreadId % (uint)pool.Length);
        for (int offset = 0; offset < pool.Length; offset++)
        {
            var candidate = pool[(preferred + offset) % pool.Length];
            if (Monitor.TryEnter(candidate))
                return candidate;
        }

        var fallback = pool[preferred];
        Monitor.Enter(fallback);
        return fallback;
    }

    private static DocumentsWriterPerThread CreateThreadLocalDocumentWriter(
        IAnalyser defaultAnalyser, IndexWriterConfig config, FieldUsageTracker fieldUsages)
    {
        IAnalyser threadLocalDefaultAnalyser = CreateOwnedAnalyser(defaultAnalyser, "DefaultAnalyser");

        var fieldAnalysers = config.GetEffectiveFieldAnalysers();
        var threadLocalFieldAnalysers = new Dictionary<string, IAnalyser>(fieldAnalysers.Count, StringComparer.Ordinal);
        foreach (var kvp in fieldAnalysers)
            threadLocalFieldAnalysers[kvp.Key] = CreateOwnedAnalyser(kvp.Value, $"FieldAnalysers['{kvp.Key}']");

        return new DocumentsWriterPerThread(threadLocalDefaultAnalyser, threadLocalFieldAnalysers, config, fieldUsages);
    }

    private static IAnalyser CreateOwnedAnalyser(IAnalyser analyser, string configurationName)
    {
        if (analyser is not IThreadLocalAnalyser owned)
        {
            throw new InvalidOperationException(
                $"{configurationName} ({analyser.GetType().FullName}) does not implement {nameof(IThreadLocalAnalyser)}. " +
                "Concurrent indexing requires an explicit independent analyser ownership contract.");
        }

        return owned.CreateThreadLocalAnalyser()
            ?? throw new InvalidOperationException($"{configurationName} returned a null thread-local analyser.");
    }
}
