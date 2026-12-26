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
    internal void PublishCompletedPrefix()
    {
        lock (_gate)
        {
            StartEligibleExecutions();
            int published = 0;
            try
            {
                while (published < _pending.Count)
                {
                    var state = _pending[published];
                    var execution = state.ExecutionTask;
                    if (execution is null || !execution.IsCompleted)
                        break;

                    // GetAwaiter preserves the physical-flush exception rather than
                    // exposing an AggregateException from implementation details.
                    var segment = execution.GetAwaiter().GetResult();
                    if (!state.Published)
                    {
                        _writer.CommittedSegments.Add(segment);
                        _writer.RetainAdmissionSequences(segment, state.DocSequences);
                        _writer.ContentChangedSinceCommit = true;
                        state.Published = true;
                        Diagnostics.AsyncIndexingDiagnostics.RecordPublishedSegments(1);
                    }
                    published++;
                }
            }
            finally
            {
                if (published > 0)
                {
                    _pending.RemoveRange(0, published);
                    _startedCount -= published;
                    Volatile.Write(ref _pendingCountSnapshot, _pending.Count);
                }
            }
        }
    }

    /// <summary>Waits for every submitted flush and publishes in reserved order.</summary>
    internal void DrainAndPublish()
    {
        while (true)
        {
            FlushPendingState[] active;
            lock (_gate)
            {
                StartEligibleExecutions();
                if (_pending.Count == 0)
                    return;
                active = _pending.Take(_startedCount).Where(static state => !state.ExecutionTask!.IsCompleted).ToArray();
            }

            // This happens with WriteLock held by the caller. Execution never
            // acquires WriteLock, so waiting cannot invert the lock order.
            // Do not let one fault skip the remaining accepted physical work:
            // disposal must retain every resource until all of it is terminal.
            // Every thread-pool thread may be waiting for WriteLock, so this thread runs what none has taken.
            foreach (var state in active)
            {
                state.RunIfNotStarted();
                try { state.ExecutionTask!.GetAwaiter().GetResult(); }
                catch { /* Selected after every accepted task is terminal. */ }
            }

            ExceptionDispatchInfo? failure = null;
            lock (_gate)
            {
                StartEligibleExecutions();
                if (_startedCount < _pending.Count || _pending.Exists(static state => !state.ExecutionTask!.IsCompleted))
                    continue;

                int published = 0;
                while (published < _pending.Count)
                {
                    var state = _pending[published];
                    try
                    {
                        var segment = state.ExecutionTask!.GetAwaiter().GetResult();
                        if (!state.Published)
                        {
                            _writer.CommittedSegments.Add(segment);
                            _writer.RetainAdmissionSequences(segment, state.DocSequences);
                            _writer.ContentChangedSinceCommit = true;
                            state.Published = true;
                            Diagnostics.AsyncIndexingDiagnostics.RecordPublishedSegments(1);
                        }
                        published++;
                    }
                    catch (Exception ex)
                    {
                        failure = ExceptionDispatchInfo.Capture(ex);
                        break;
                    }
                }

                // All snapshots are terminal and have released their owned memory.
                // A failed reserved state prevents later work from becoming writer-visible.
                _pending.Clear();
                _startedCount = 0;
                Volatile.Write(ref _pendingCountSnapshot, 0);
            }

            failure?.Throw();
            return;
        }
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
    }
}
