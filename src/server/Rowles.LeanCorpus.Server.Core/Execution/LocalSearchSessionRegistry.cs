using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Rowles.LeanCorpus.Server.Core.Execution;

/// <summary>Tracks open search sessions, enforces the session budget and releases expired sessions.</summary>
internal sealed class LocalSearchSessionRegistry : IDisposable
{
    private readonly ConcurrentDictionary<string, LocalSearchSession> _sessions = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly ITimer _sweeper;
    private readonly int _maximumSessions;
    private int _reserved;
    private int _disposed;

    internal LocalSearchSessionRegistry(int maximumSessions, TimeProvider time)
    {
        _maximumSessions = maximumSessions;
        _time = time;
        _sweeper = time.CreateTimer(static state => ((LocalSearchSessionRegistry)state!).Sweep(), this, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    internal DateTimeOffset Now => _time.GetUtcNow();

    internal int Count => _sessions.Count;

    /// <summary>Reserves room for one session; false when the budget is used.</summary>
    internal bool TryReserve()
    {
        Sweep();
        if (Interlocked.Increment(ref _reserved) <= _maximumSessions)
            return true;
        Interlocked.Decrement(ref _reserved);
        return false;
    }

    /// <summary>Returns a reservation that did not become a session.</summary>
    internal void CancelReservation() => Interlocked.Decrement(ref _reserved);

    /// <summary>Adds an opened session against its reservation.</summary>
    internal void Add(LocalSearchSession session)
    {
        if (!_sessions.TryAdd(session.Id, session))
            throw new InvalidOperationException("A search session identifier was reused.");
        if (Volatile.Read(ref _disposed) != 0 && _sessions.TryRemove(session.Id, out _))
        {
            Interlocked.Decrement(ref _reserved);
            session.Dispose();
        }
    }

    /// <summary>Finds an open session for an index.</summary>
    internal LocalSearchSession? Find(string indexName, string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out LocalSearchSession? session)
            || !string.Equals(session.IndexName, indexName, StringComparison.Ordinal))
            return null;
        if (!session.IsClosed(Now))
            return session;
        Remove(session);
        return null;
    }

    /// <summary>Closes and forgets a session; false when no open session has that identifier on the index.</summary>
    internal bool Close(string indexName, string sessionId, out LocalSearchSession? closed)
    {
        closed = Find(indexName, sessionId);
        if (closed is null)
            return false;
        Remove(closed);
        return true;
    }

    internal static string NewIdentifier() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private void Remove(LocalSearchSession session)
    {
        if (_sessions.TryRemove(new KeyValuePair<string, LocalSearchSession>(session.Id, session)))
            Interlocked.Decrement(ref _reserved);
        session.Dispose();
    }

    private void Sweep()
    {
        DateTimeOffset now = Now;
        foreach (LocalSearchSession session in _sessions.Values)
        {
            if (session.IsClosed(now))
                Remove(session);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _sweeper.Dispose();
        foreach (LocalSearchSession session in _sessions.Values)
            Remove(session);
    }
}
