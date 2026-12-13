namespace Rowles.LeanCorpus.Index.Indexer;

internal enum WriterSyncPoint
{
    // The channel owns the command. Observe only, before signalling the consumer.
    AsyncCommandAdmitted,
    // Under the submission gate after ownership transfer. Do not wait for another submission.
    FlushSubmissionReserved,
    // Detached execution owns the snapshot. Start may fail, completion must allow clean-up.
    PhysicalFlushStarted,
    PhysicalFlushCompleted,
    // Block admission holds the gate. Exceptions unwind acquired permits.
    AdmissionPermitAcquired,
    // Merge owns its sources. Stored-field processing runs outside the publication lock.
    MergeStarting,
    MergeCheckpoint,
    // The prepared marker has not been published. Failure is recoverable.
    CommitBeforePublication
}

internal readonly record struct WriterSyncContext(IndexWriter Owner, WriterSyncPoint Point, int DocumentCount, int SegmentOrdinal, string? Detail);

internal delegate void WriterSyncSink(in WriterSyncContext context);

public sealed partial class IndexWriter
{
    private SyncRegistration? _syncRegistration;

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
        if (registration is not null)
            registration.Sink(new WriterSyncContext(this, point, documentCount, segmentOrdinal, detail));
    }

    internal Action<string>? MergeCheckpointObserver =>
        Volatile.Read(ref _syncRegistration) is null ? null : OnMergeCheckpoint;

    private void OnMergeCheckpoint(string phase) =>
        NotifySyncPoint(WriterSyncPoint.MergeCheckpoint, detail: phase);

    private sealed class SyncRegistration(IndexWriter owner, WriterSyncSink sink) : IDisposable
    {
        internal WriterSyncSink Sink { get; } = sink;

        public void Dispose() => Interlocked.CompareExchange(ref owner._syncRegistration, null, this);
    }
}
