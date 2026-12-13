namespace Rowles.LeanCorpus.Index.Indexer;

internal enum WriterSyncPoint
{
    // The channel owns the command. Observe only, before signalling the consumer.
    AsyncCommandAdmitted
}

internal readonly record struct WriterSyncContext(IndexWriter Owner, WriterSyncPoint Point, int DocumentCount);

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

    internal void NotifySyncPoint(WriterSyncPoint point, int documentCount = 0)
    {
        var registration = Volatile.Read(ref _syncRegistration);
        if (registration is not null)
            registration.Sink(new WriterSyncContext(this, point, documentCount));
    }

    private sealed class SyncRegistration(IndexWriter owner, WriterSyncSink sink) : IDisposable
    {
        internal WriterSyncSink Sink { get; } = sink;

        public void Dispose() => Interlocked.CompareExchange(ref owner._syncRegistration, null, this);
    }
}
