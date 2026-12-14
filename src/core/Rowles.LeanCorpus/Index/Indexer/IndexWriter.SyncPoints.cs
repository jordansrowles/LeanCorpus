using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    private SyncRegistration? _syncRegistration;
    private CheckpointRegistration? _checkpointRegistration;

    internal Action<StoreCheckpoint>? CheckpointObserver => Volatile.Read(ref _checkpointRegistration)?.Callback;

    internal CheckpointRegistration RegisterCheckpointObserver(Action<StoreCheckpoint> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var registration = new CheckpointRegistration(this, callback);
        if (Interlocked.CompareExchange(ref _checkpointRegistration, registration, null) is not null)
            throw new InvalidOperationException("A checkpoint observer is already registered.");
        return registration;
    }

    internal sealed class CheckpointRegistration : IDisposable
    {
        private readonly IndexWriter _owner;
        private readonly Action<StoreCheckpoint> _observe;
        private Exception? _failure;
        internal Action<StoreCheckpoint> Callback { get; }
        internal Exception? Failure => Volatile.Read(ref _failure);

        internal CheckpointRegistration(IndexWriter owner, Action<StoreCheckpoint> observe)
        {
            _owner = owner;
            _observe = observe;
            Callback = Observe;
        }

        private void Observe(StoreCheckpoint point)
        {
            if (Volatile.Read(ref _owner._checkpointRegistration) != this)
                return;
            try { _observe(point); }
            catch (Exception error) { Interlocked.CompareExchange(ref _failure, error, null); }
        }

        public void Dispose() => Interlocked.CompareExchange(ref _owner._checkpointRegistration, null, this);
    }


    internal IDisposable RegisterSyncSink(WriterSyncSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var registration = new SyncRegistration(this, sink);
        if (Interlocked.CompareExchange(ref _syncRegistration, registration, null) is not null)
            throw new InvalidOperationException("This writer already has a sync point observer.");
        return registration;
    }

    internal void NotifySyncPoint(WriterSyncPoint point, int documentCount = 0, int segmentOrdinal = -1, string? detail = null)
    {
        var registration = Volatile.Read(ref _syncRegistration);
        if (registration is null)
            return;

        try
        {
            registration.Sink(new WriterSyncContext(this, point, documentCount, segmentOrdinal, detail));
        }
        catch (Exception error) when (point is WriterSyncPoint.AsyncCommandAdmitted
            or WriterSyncPoint.FlushSubmissionReserved or WriterSyncPoint.PhysicalFlushCompleted)
        {
            // Ownership has transferred. Report the failure to the test after the writer has drained.
            registration.RecordFailure(error);
        }
    }

    internal Action<string>? MergeCheckpointObserver =>
        Volatile.Read(ref _syncRegistration) is null ? null : OnMergeCheckpoint;

    private void OnMergeCheckpoint(string phase) =>
        NotifySyncPoint(WriterSyncPoint.MergeCheckpoint, detail: phase);

    private sealed class SyncRegistration(IndexWriter owner, WriterSyncSink sink) : IDisposable
    {
        internal WriterSyncSink Sink { get; } = sink;

        private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _failure;

        internal void RecordFailure(Exception error) =>
            Interlocked.CompareExchange(ref _failure, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error), null);

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref owner._syncRegistration, null, this) == this)
                Volatile.Read(ref _failure)?.Throw();
        }
    }
}
