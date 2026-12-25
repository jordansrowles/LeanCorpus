using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>
/// Remembers the responses of recent idempotent writes, bounded by count. A key is claimed before its write executes,
/// so concurrent requests with one key never both execute: an identical request waits for and replays the first
/// outcome, and a different request is refused as a conflict before it changes anything.
/// </summary>
internal sealed class IdempotencyStore(int capacity)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    /// <summary>Claims <paramref name="key"/> for a write, or finds the request that already holds it.</summary>
    internal Lookup Claim(string key, string fingerprint)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out Entry? existing))
            {
                return string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal)
                    ? new Lookup(null, existing.Outcome.Task, Conflict: false)
                    : new Lookup(null, null, Conflict: true);
            }
            Entry entry = new(fingerprint);
            _entries[key] = entry;
            _order.Enqueue(key);
            Evict();
            return new Lookup(new Reservation(this, key, entry), null, Conflict: false);
        }
    }

    /// <summary>Drops the oldest finished entries beyond the capacity; a write still in flight keeps its claim.</summary>
    private void Evict()
    {
        int inFlight = 0;
        while (_entries.Count > capacity && _order.Count > inFlight && _order.TryDequeue(out string? oldest))
        {
            if (_entries.TryGetValue(oldest, out Entry? entry) && !entry.Outcome.Task.IsCompleted)
            {
                _order.Enqueue(oldest);
                inFlight++;
                continue;
            }
            _entries.Remove(oldest);
        }
    }

    private void Release(string key, Entry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out Entry? current) && ReferenceEquals(current, entry))
                _entries.Remove(key);
        }
    }

    /// <summary>The result of <see cref="Claim"/>: a reservation to execute, a request to wait for, or a conflict.</summary>
    /// <param name="Reservation">Set when this request owns the key and must execute the write.</param>
    /// <param name="Pending">
    /// Set when an identical request owns the key. Completes with its response, or with <see langword="null"/> when that
    /// request failed without a response, in which case the key is free to claim again.
    /// </param>
    /// <param name="Conflict">Whether the key belongs to a different request.</param>
    internal readonly record struct Lookup(Reservation? Reservation, Task<BulkDocumentsResponse?>? Pending, bool Conflict);

    /// <summary>A claimed key. Complete it with the response, or dispose it to release the key after a failure.</summary>
    internal sealed class Reservation(IdempotencyStore store, string key, Entry entry) : IDisposable
    {
        internal void Complete(BulkDocumentsResponse response) => entry.Outcome.TrySetResult(response);

        public void Dispose()
        {
            if (entry.Outcome.Task.IsCompleted)
                return;
            store.Release(key, entry);
            entry.Outcome.TrySetResult(null);
        }
    }

    internal sealed class Entry(string fingerprint)
    {
        internal string Fingerprint { get; } = fingerprint;

        internal TaskCompletionSource<BulkDocumentsResponse?> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
