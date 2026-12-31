using System.Runtime.ExceptionServices;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Owns detached DWPT flushes. Physical work is admitted independently from
/// logical ordering, while publication remains a short writer-lock operation.
/// </summary>
internal sealed class FlushCoordinator
{
    private readonly IndexWriter _writer;
    private readonly Lock _gate = new();
    private readonly List<FlushPendingState> _pending = [];
    // Published copy of _pending.Count for the per-document merge throttle, which must not take _gate.
    private int _pendingCountSnapshot;
    private int _activeExecutions;
    // The states before this one have been started. They start in order.
    private int _startedCount;
    private long _submittedTotal;
    // Of all flushes ever submitted, those beyond this number are written but not published.
    private long _publishThrough = long.MaxValue;

    internal FlushCoordinator(IndexWriter writer) => _writer = writer;

    /// <summary>
    /// Transfers a detached snapshot to the coordinator. Ordinal and sequence
    /// reservation happen under the same gate as pending-queue insertion, so
    /// physical publication cannot be reordered by a submitter race.
    /// </summary>
    internal int Submit(DwptFlushSnapshot snapshot, int commitGeneration)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            int segmentOrdinal = _writer.ReserveSegmentOrdinal();
            long seqStart = 0;
            long seqEnd = 0;
#pragma warning disable CS0618 // Deprecated sequence ranges stay supported until 5.0 (ADR061).
            if (_writer.Config.TrackSequenceNumbers)
            {
                seqEnd = Interlocked.Add(ref _writer.NextSequenceNumberMut, snapshot.DocCount);
                seqStart = seqEnd - snapshot.DocCount;
            }
#pragma warning restore CS0618
            _pending.Add(new FlushPendingState(
                snapshot,
                segmentOrdinal,
                commitGeneration,
                seqStart,
                seqEnd));
            _submittedTotal++;
            Volatile.Write(ref _pendingCountSnapshot, _pending.Count);
            _writer.NotifySyncPoint(WriterSyncPoint.FlushSubmissionReserved, segmentOrdinal: segmentOrdinal);
            StartEligibleExecutions();
            return segmentOrdinal;
        }
    }

    /// <summary>
    /// Publishes the completed contiguous prefix. The caller owns WriteLock,
    /// preserving the global order: WriteLock then coordinator gate.
    /// </summary>
    internal void PublishCompletedPrefix() => PublishPrefix(stopAtFailure: false);

    /// <summary>
    /// As <see cref="PublishCompletedPrefix"/>, but leaves a failed flush where it is, for a caller that cannot report it.
    /// </summary>
    internal void PublishSuccessfulPrefix() => PublishPrefix(stopAtFailure: true);

    private void PublishPrefix(bool stopAtFailure)
    {
        lock (_gate)
        {
            StartEligibleExecutions();
            int published = 0;
            int limit = Awaited(_publishThrough, failure: null);
            try
            {
                while (published < limit && _pending[published].ExecutionTask is { IsCompleted: true } execution
                    && (execution.IsCompletedSuccessfully || !stopAtFailure))
                {
                    Publish(_pending[published]);
                    published++;
                }
            }
            finally
            {
                RemovePending(published);
            }
        }
    }

    /// <summary>
    /// Waits for every flush submitted before this call and publishes them in reserved order. Later ones stay pending:
    /// other threads can submit them faster than they are written, and then waiting for all of them would never end.
    /// </summary>
    internal void DrainAndPublish()
    {
        long target;
        lock (_gate)
            target = Math.Min(_submittedTotal, _publishThrough);
        ExceptionDispatchInfo? failure = null;
        while (true)
        {
            FlushPendingState[] active;
            lock (_gate)
            {
                StartEligibleExecutions();
                int count = Awaited(target, failure);
                if (count == 0)
                    break;
                active = _pending.Take(Math.Min(count, _startedCount)).Where(static state => !state.ExecutionTask!.IsCompleted).ToArray();
            }

            // This happens with WriteLock held by the caller. Execution never
            // acquires WriteLock, so waiting cannot invert the lock order.
            // Do not let one fault skip the remaining accepted physical work:
            // disposal must retain every resource until all of it is terminal.
            // Every thread-pool thread may be waiting for WriteLock, so this thread runs what none has taken.
            FinishAll(active);

            lock (_gate)
            {
                StartEligibleExecutions();
                int count = Awaited(target, failure);
                if (_startedCount < count || _pending.Take(count).Any(static state => !state.ExecutionTask!.IsCompleted))
                    continue;

                if (failure is not null)
                {
                    // All snapshots are terminal and have released their owned memory.
                    // A failed reserved state prevents later work from becoming writer-visible.
                    RemovePending(count);
                    break;
                }

                int published = 0;
                try
                {
                    while (published < count)
                    {
                        Publish(_pending[published]);
                        published++;
                    }
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }

                RemovePending(published);
            }
        }

        failure?.Throw();
    }

    /// <summary>
    /// Keeps every flush submitted from now on from being published, until <see cref="ReleaseLater"/>. They are written
    /// as usual. The caller holds the write lock.
    /// </summary>
    internal void HoldLater()
    {
        lock (_gate)
            Volatile.Write(ref _publishThrough, _submittedTotal);
    }

    /// <summary>
    /// Whether as many flushes are held back as can be written at once. More of them would make the next commit longer than
    /// this one, and the one after that longer still. Read without the coordinator gate, because every added document asks.
    /// </summary>
    internal bool HoldsEnough
        => Volatile.Read(ref _submittedTotal) - Volatile.Read(ref _publishThrough) >= _writer.Config.MaxConcurrentFlushes;

    /// <summary>Ends <see cref="HoldLater"/>. The caller holds the write lock.</summary>
    internal void ReleaseLater()
    {
        lock (_gate)
            Volatile.Write(ref _publishThrough, long.MaxValue);
    }

    /// <summary>
    /// Waits until every flush before <see cref="HoldLater"/> is written, and publishes none. The caller does not hold the
    /// write lock, so that updates and deletes go on. A failure is left for <see cref="DrainAndPublish"/> to report.
    /// </summary>
    internal void WaitForHeld()
    {
        long target;
        lock (_gate)
            target = Math.Min(_submittedTotal, _publishThrough);
        while (!_writer.HasIndexingFailed)
        {
            FlushPendingState[] active;
            lock (_gate)
            {
                StartEligibleExecutions();
                int count = Awaited(target, failure: null);
                active = _pending.Take(Math.Min(count, _startedCount)).Where(static state => !state.ExecutionTask!.IsCompleted).ToArray();
                if (active.Length == 0 && _startedCount >= count)
                    return;
            }

            FinishAll(active);
        }
    }

    /// <summary>Waits until every one of these started flushes has ended, whether it failed or not.</summary>
    private static void FinishAll(FlushPendingState[] active)
    {
        foreach (var state in active)
        {
            state.RunIfNotStarted();
            try { state.ExecutionTask!.GetAwaiter().GetResult(); }
            catch { /* Whoever publishes the flush reports it. */ }
        }
    }

    /// <summary>
    /// The number of pending flushes that a drain still waits for. After a failure that is all of them, because none can be
    /// published any more. The failed writer accepts no new documents, so there is an end to them. Caller holds the gate.
    /// </summary>
    private int Awaited(long target, ExceptionDispatchInfo? failure)
        => failure is not null ? _pending.Count : (int)Math.Clamp(target - (_submittedTotal - _pending.Count), 0, _pending.Count);

    /// <summary>Makes a finished flush part of the writer's segments, or throws what stopped it. Caller holds the gate.</summary>
    private void Publish(FlushPendingState state)
    {
        // GetAwaiter preserves the physical-flush exception rather than
        // exposing an AggregateException from implementation details.
        var segment = state.ExecutionTask!.GetAwaiter().GetResult();
        if (state.Published)
            return;
        _writer.CommittedSegments.Add(segment);
        _writer.RetainAdmissionSequences(segment, state.DocSequences);
        _writer.ContentChangedSinceCommit = true;
        state.Published = true;
        Diagnostics.AsyncIndexingDiagnostics.RecordPublishedSegments(1);
    }

    private void RemovePending(int count)
    {
        if (count == 0)
            return;
        _pending.RemoveRange(0, count);
        _startedCount -= count;
        Volatile.Write(ref _pendingCountSnapshot, _pending.Count);
    }

    /// <summary>Waits until an accepted physical flush reaches a terminal state.</summary>
    internal bool WaitForPhysicalProgress()
    {
        FlushPendingState[] active;
        lock (_gate)
        {
            StartEligibleExecutions();
            active = _pending.Take(_startedCount).Where(static state => !state.ExecutionTask!.IsCompleted).ToArray();
            if (active.Length == 0)
                return false;
        }

        // Making progress must not depend on a free thread-pool thread.
        if (active.Any(static state => state.RunIfNotStarted()))
            return true;

        // Waiting on a snapshot of incomplete work cannot miss a completion
        // that occurred before this method acquired the coordinator gate.
        Task.WhenAny(active.Select(static state => state.ExecutionTask!)).GetAwaiter().GetResult();
        return true;
    }

    internal int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>Pending flush count read without the coordinator gate; may lag by one transition.</summary>
    internal int PendingCountUnlocked => Volatile.Read(ref _pendingCountSnapshot);

    internal bool HasPendingFlush
    {
        get { lock (_gate) return _pending.Count != 0; }
    }

    /// <summary>
    /// Counts pending states which still retain a detached snapshot. This is
    /// internal diagnostic state used by deterministic ownership tests.
    /// </summary>
    internal int RetainedSnapshotCountForTests
    {
        get
        {
            lock (_gate)
                return _pending.Count(static state => state.SnapshotRetainedForTests);
        }
    }

    private void StartEligibleExecutions()
    {
        while (_activeExecutions < _writer.Config.MaxConcurrentFlushes && _startedCount < _pending.Count)
        {
            var next = _pending[_startedCount++];
            _activeExecutions++;
            if (OperatingSystem.IsBrowser())
            {
                // Complete physical work before returning to the event loop. Keep the same
                // task-based publication/failure ownership as the desktop coordinator.
                try { next.ExecutionTask = Task.FromResult(Execute(next)); }
                catch (Exception error) { next.ExecutionTask = Task.FromException<SegmentInfo>(error); }
                finally { _activeExecutions--; }
                continue;
            }
            next.Queue(() => Execute(next));
            _ = next.ExecutionTask!.ContinueWith(
                static (_, state) => ((FlushCoordinator)state!).ExecutionFinished(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private SegmentInfo Execute(FlushPendingState state)
    {
        var snapshot = state.TakeSnapshotForExecution();
        try
        {
            Interlocked.Increment(ref _writer.ActiveFlushCount);
            _writer.NotifySyncPoint(WriterSyncPoint.PhysicalFlushStarted, segmentOrdinal: state.SegmentOrdinal);
            var segment = SegmentFlusher.FlushFromSnapshot(snapshot, _writer.Config,
                _writer.Directory.DirectoryPath, state.SegmentOrdinal,
                state.CommitGeneration, state.SeqStart, state.SeqEnd, out int[]? inversePerm,
                _writer.CompoundPacks, _writer.Trace);
            state.DocSequences = OrderDocSequences(snapshot.DocSequences, inversePerm);
            return segment;
        }
        catch (Exception ex)
        {
            _writer.MarkIndexingFailed(ex);
            // A failed detached flush is never publishable. Remove any files
            // created before the physical failure so reopening cannot mistake
            // partial output for an orphaned completed segment.
            CommitManager.DeleteSegmentFiles(
                $"seg_{state.SegmentOrdinal}",
                _writer.Directory,
                _writer.Config.CodecCatalog);
            throw;
        }
        finally
        {
            try
            {
                _writer.NotifySyncPoint(WriterSyncPoint.PhysicalFlushCompleted, segmentOrdinal: state.SegmentOrdinal);
            }
            finally
            {
                snapshot.Dispose();
                if (state.PendingBytesAccounted)
                    Interlocked.Add(ref _writer.PendingFlushBytes, -state.EstimatedBytes);
                Interlocked.Decrement(ref _writer.ActiveFlushCount);
            }
        }
    }

    /// <summary>Maps admission numbers from buffer order to segment order after an index sort.</summary>
    private static long[] OrderDocSequences(List<long> bufferOrder, int[]? inversePerm)
    {
        var segmentOrder = new long[bufferOrder.Count];
        for (int i = 0; i < bufferOrder.Count; i++)
            segmentOrder[inversePerm is null ? i : inversePerm[i]] = bufferOrder[i];
        return segmentOrder;
    }

    private void ExecutionFinished()
    {
        lock (_gate)
        {
            _activeExecutions--;
            StartEligibleExecutions();
        }

        OfferForMerging();
    }

    /// <summary>
    /// Publishes the finished flushes to the writer and starts a merge if the policy finds one, so that a long load without
    /// commits does not end with every segment it wrote. This never waits for the write lock, because a commit that holds it
    /// may be waiting for flushes. A later flush or that commit does it then. <see cref="IndexWriter.GetNrtSegments"/> calls
    /// this too, because the flushes that it waits for find the lock held.
    /// </summary>
    internal void OfferForMerging()
    {
        // There, a merge would run on the caller's thread.
        if (OperatingSystem.IsBrowser())
            return;
        if (_writer.HasIndexingFailed || _writer.WriteLock.IsHeldByCurrentThread || !_writer.WriteLock.TryEnter())
            return;
        try
        {
            PublishSuccessfulPrefix();
            MergeScheduler.ScheduleBackgroundMerge(_writer);
        }
        catch (Exception exception)
        {
            // No caller asked for this merge. The next commit tries again, and has one to tell.
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "background-merge-during-load");
        }
        finally
        {
            _writer.WriteLock.Exit();
        }
    }
}
