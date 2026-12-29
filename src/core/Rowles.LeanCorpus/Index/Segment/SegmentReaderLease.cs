using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

internal struct SegmentReaderLease : IDisposable
{
    private BoundedLruCache<string, SegmentReaderState>.Lease _lease;
    private readonly SegmentReaderState _state;
    private LifetimeLease _operationLease;
    private LifetimeLease _directoryLease;

    internal SegmentReaderLease(
        BoundedLruCache<string, SegmentReaderState>.Lease lease,
        LifetimeLease operationLease,
        LifetimeLease directoryLease)
    {
        _lease = lease;
        _state = lease.Value;
        _operationLease = operationLease;
        _directoryLease = directoryLease;
    }

    internal SegmentReaderLease(SegmentReaderState state)
    {
        _lease = default;
        _state = state;
        _operationLease = default;
        _directoryLease = default;
    }

    internal SegmentReaderLease(
        SegmentReaderState state,
        LifetimeLease operationLease,
        LifetimeLease directoryLease)
    {
        _lease = default;
        _state = state;
        _operationLease = operationLease;
        _directoryLease = directoryLease;
    }

    internal SegmentReaderState State => _state;

    internal LifetimeLease DetachStateLifetimeLease() => _lease.Detach();

    public void Dispose()
    {
        Exception? firstFailure = null;
        try { _lease.Dispose(); }
        catch (Exception exception) { firstFailure = exception; }
        try { _operationLease.Dispose(); }
        catch (Exception exception) { firstFailure ??= exception; }
        try { _directoryLease.Dispose(); }
        catch (Exception exception) { firstFailure ??= exception; }

        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }
}

internal struct SegmentQueryLease : IDisposable
{
    private SegmentReader.QueryPinContext? _context;
    private readonly long _token;

    internal SegmentQueryLease(SegmentReader.QueryPinContext context, long token)
    {
        _context = context;
        _token = token;
    }

    public void Dispose()
    {
        var context = _context;
        if (context is null)
            return;

        context.Release(_token);
        _context = null;
    }
}
