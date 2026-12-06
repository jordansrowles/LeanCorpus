using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Execution;

/// <summary>
/// A point-in-time search session: one physical runtime pin and one searcher lease, held between requests until the
/// session is closed, expires or its index changes runtime.
/// </summary>
/// <remarks>
/// A request uses the session only while it holds the index's operation gate, which every runtime transition also
/// takes, so the handle can release the session safely before a transition. The expiry sweeper does not hold the gate:
/// a close it requests while a request is using the session is deferred until that request leaves.
/// </remarks>
internal sealed class LocalSearchSession : IDisposable
{
    private readonly object _sync = new();
    private readonly IDisposable _pin;
    private long _expiresTicks;
    private int _users;
    private bool _closeRequested;
    private bool _released;

    internal LocalSearchSession(string id, string indexName, LocalIndexHandle handle, IndexRuntime runtime, IDisposable pin, SearcherLease lease, TimeSpan keepAlive, DateTimeOffset now)
    {
        Id = id;
        IndexName = indexName;
        Handle = handle;
        Runtime = runtime;
        _pin = pin;
        Lease = lease;
        KeepAlive = keepAlive;
        _expiresTicks = (now + keepAlive).UtcTicks;
    }

    internal string Id { get; }

    internal string IndexName { get; }

    internal LocalIndexHandle Handle { get; }

    internal IndexRuntime Runtime { get; }

    internal SearcherLease Lease { get; }

    internal TimeSpan KeepAlive { get; }

    internal long CommitGeneration => Lease.CommitGeneration;

    internal DateTimeOffset ExpiresUtc => new(Interlocked.Read(ref _expiresTicks), TimeSpan.Zero);

    /// <summary>Whether the session can no longer be used.</summary>
    internal bool IsClosed(DateTimeOffset now)
    {
        lock (_sync)
            return _closeRequested || now.UtcTicks > _expiresTicks;
    }

    /// <summary>Starts one use of the session and extends its keep-alive; false when it is closed or expired.</summary>
    internal bool TryEnter(DateTimeOffset now)
    {
        lock (_sync)
        {
            if (_closeRequested || now.UtcTicks > _expiresTicks)
                return false;
            _users++;
            _expiresTicks = (now + KeepAlive).UtcTicks;
            return true;
        }
    }

    /// <summary>Ends one use of the session, releasing it if a close was requested meanwhile.</summary>
    internal void Exit(DateTimeOffset now)
    {
        bool release;
        lock (_sync)
        {
            _users--;
            _expiresTicks = Math.Max(_expiresTicks, (now + KeepAlive).UtcTicks);
            release = _closeRequested && _users == 0 && !_released;
            if (release)
                _released = true;
        }
        if (release)
            ReleaseCore();
    }

    /// <summary>Closes the session; the snapshot is released now, or when the last current use ends.</summary>
    public void Dispose()
    {
        bool release;
        lock (_sync)
        {
            _closeRequested = true;
            release = _users == 0 && !_released;
            if (release)
                _released = true;
        }
        if (release)
            ReleaseCore();
    }

    private void ReleaseCore()
    {
        Handle.RemoveHeldSnapshot(this);
        try { Lease.Dispose(); }
        finally { _pin.Dispose(); }
    }
}
