using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// Thread-safe bounded LRU whose leases prevent active values from being evicted.
/// </summary>
internal sealed class BoundedLruCache<TKey, TValue> : IDisposable, ILifetimeLeaseOwner
    where TKey : notnull
    where TValue : class, IDisposable
{
    private readonly int _capacity;
    private readonly long _maxRetainedBytes;
    private readonly Func<TValue, SegmentReaderCacheResourceUsage>? _resourceUsageSelector;
    private readonly Dictionary<TKey, Entry> _entries;
    private readonly LinkedList<Entry> _lru = [];
    private readonly Lock _lock = new();
    private readonly Action<AggregateException>? _cleanupFailureReporter;
    private SegmentReaderCacheResourceUsage _retainedResources;
    private long _loadCount;
    private long _evictionCount;
    private bool _disposed;

    internal BoundedLruCache(
        int capacity,
        IEqualityComparer<TKey>? comparer = null,
        Action<AggregateException>? cleanupFailureReporter = null,
        long maxRetainedBytes = long.MaxValue,
        Func<TValue, SegmentReaderCacheResourceUsage>? resourceUsageSelector = null)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Cache capacity must be at least one.");
        if (maxRetainedBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(maxRetainedBytes), maxRetainedBytes,
                "Cache retained-byte capacity must be at least one.");
        _capacity = capacity;
        _maxRetainedBytes = maxRetainedBytes;
        _resourceUsageSelector = resourceUsageSelector;
        _entries = new Dictionary<TKey, Entry>(capacity, comparer);
        _cleanupFailureReporter = cleanupFailureReporter;
    }

    internal int Count { get { lock (_lock) return _entries.Count; } }

    internal SegmentReaderCacheResourceMetrics Metrics
    {
        get
        {
            lock (_lock)
                return new SegmentReaderCacheResourceMetrics(
                    _entries.Count, _evictionCount, _retainedResources.TotalBytes,
                    _maxRetainedBytes, _retainedResources);
        }
    }

    internal long LoadCount => Volatile.Read(ref _loadCount);

    internal Lease Acquire(TKey key, Func<TValue> valueFactory)
    {
        Entry entry;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(key, out entry!))
            {
                entry.LeaseCount++;
                Touch(entry);
                // Nothing is loaded and nothing grows, so there is nothing to weigh or evict. Release does that.
                if (entry.Ready is { } ready)
                    return new Lease(this, entry, ready);
            }
            else
            {
                entry = new Entry(key, valueFactory) { LeaseCount = 1 };
                entry.Node = _lru.AddFirst(entry);
                _entries.Add(key, entry);
            }
        }

        TValue value;
        try
        {
            value = entry.GetValue();
            if (entry.MarkLoaded())
                Interlocked.Increment(ref _loadCount);
            SegmentReaderCacheResourceUsage? resources = MeasureResources(entry, value);
            lock (_lock)
            {
                UpdateResources(entry, resources);
                entry.Ready = value;
            }
        }
        catch
        {
            RetireFailedAcquire(entry);
            throw;
        }

        var lease = new Lease(this, entry, value);
        Trim();
        return lease;
    }

    /// <summary>
    /// Returns the loaded values that <paramref name="share"/> accepts, the longest unused first. The values stay in this
    /// cache too, so <paramref name="share"/> must make sure that a value outlives its disposal here.
    /// </summary>
    internal List<(TKey Key, TValue Value)> ShareLoaded(Func<TKey, TValue, bool> share)
    {
        var shared = new List<(TKey, TValue)>();
        lock (_lock)
        {
            for (var node = _lru.Last; node is not null; node = node.Previous)
            {
                if (node.Value.TryGetCreated(out var value) && share(node.Value.Key, value))
                    shared.Add((node.Value.Key, value));
            }
        }

        return shared;
    }

    /// <summary>Takes over a loaded value, which this cache disposes in its turn.</summary>
    internal void Add(TKey key, TValue value)
    {
        var entry = new Entry(key, () => value) { LeaseCount = 1 };
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _entries.Add(key, entry);
            entry.Node = _lru.AddFirst(entry);
        }

        entry.Ready = entry.GetValue();
        entry.MarkLoaded();
        Release(entry);
    }

    private void RetireFailedAcquire(Entry entry)
    {
        List<TValue>? toDispose = null;
        lock (_lock)
        {
            if (entry.LeaseCount > 0)
                entry.LeaseCount--;
            RetireEntry(entry);
            AddForDisposal(ref toDispose, TakeRetiredValue(entry));
        }

        ReportDisposalFailure(DisposeValues(toDispose));
    }

    private void Release(Entry entry)
    {
        Exception? accountingFailure = null;
        SegmentReaderCacheResourceUsage? resources = null;
        try
        {
            if (entry.Ready is { } value)
                resources = MeasureResources(entry, value);
        }
        catch (Exception exception)
        {
            accountingFailure = exception;
        }

        List<TValue>? toDispose = null;
        lock (_lock)
        {
            UpdateResources(entry, resources);
            if (entry.LeaseCount > 0)
                entry.LeaseCount--;
            if (accountingFailure is not null)
                RetireEntry(entry);

            AddForDisposal(ref toDispose, TakeRetiredValue(entry));
            List<TValue>? evicted = CollectEvictions();
            if (evicted is not null)
                (toDispose ??= []).AddRange(evicted);
        }

        AggregateException? disposalFailure = DisposeValues(toDispose);
        ReportDisposalFailure(disposalFailure);
        if (accountingFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(accountingFailure).Throw();
    }

    void ILifetimeLeaseOwner.ReleaseLease(object token) => Release((Entry)token);

    /// <summary>Weighs a value outside the lock. The caller holds a lease, so the value cannot be disposed meanwhile.</summary>
    private SegmentReaderCacheResourceUsage? MeasureResources(Entry entry, TValue value)
        => entry.Retired ? null : _resourceUsageSelector?.Invoke(value);

    /// <summary>Counts what was measured, in the lock. A retired entry is in no total any more.</summary>
    private void UpdateResources(Entry entry, SegmentReaderCacheResourceUsage? measured)
    {
        if (measured is not { } resources || entry.Retired)
            return;

        _retainedResources -= entry.Resources;
        entry.Resources = resources;
        _retainedResources += resources;
    }

    private void RetireEntry(Entry entry)
    {
        if (entry.Retired)
            return;

        entry.Retired = true;
        if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
        {
            _entries.Remove(entry.Key);
            _retainedResources -= entry.Resources;
            entry.Resources = default;
        }

        if (entry.Node is not null)
        {
            _lru.Remove(entry.Node);
            entry.Node = null;
        }
    }

    private static TValue? TakeRetiredValue(Entry entry)
    {
        if (!entry.Retired || entry.LeaseCount != 0 || entry.DisposalStarted)
            return null;

        entry.DisposalStarted = true;
        return entry.TryGetCreated(out var value) ? value : null;
    }

    private static void AddForDisposal(ref List<TValue>? values, TValue? value)
    {
        if (value is not null)
            (values ??= []).Add(value);
    }

    private void Trim()
    {
        List<TValue>? toDispose;
        lock (_lock)
            toDispose = CollectEvictions();
        ReportDisposalFailure(DisposeValues(toDispose));
    }

    private List<TValue>? CollectEvictions()
    {
        List<TValue>? values = null;
        while (_entries.Count > (_disposed ? 0 : _capacity)
            || (!_disposed && _retainedResources.TotalBytes > _maxRetainedBytes))
        {
            var node = _lru.Last;
            while (node is not null && node.Value.LeaseCount != 0)
                node = node.Previous;
            if (node is null)
                break;

            var entry = node.Value;
            RetireEntry(entry);
            _evictionCount++;
            AddForDisposal(ref values, TakeRetiredValue(entry));
        }
        return values;
    }

    private void Touch(Entry entry)
    {
        if (entry.Node is null || ReferenceEquals(entry.Node, _lru.First))
            return;
        _lru.Remove(entry.Node);
        _lru.AddFirst(entry.Node);
    }

    private static AggregateException? DisposeValues(List<TValue>? values)
    {
        if (values is null)
            return null;

        List<Exception>? failures = null;
        foreach (var value in values)
        {
            try
            {
                value.Dispose();
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        return failures is null
            ? null
            : new AggregateException("One or more cached values failed to dispose.", failures);
    }

    private void ReportDisposalFailure(AggregateException? failure)
    {
        if (failure is null)
            return;

        if (_cleanupFailureReporter is null)
        {
            TraceCleanupFailure("Bounded LRU cache cleanup failed: {0}", failure);
            return;
        }

        try
        {
            _cleanupFailureReporter(failure);
        }
        catch (Exception reporterFailure)
        {
            var combined = new AggregateException(
                "The cache cleanup failure reporter also failed.", failure, reporterFailure);
            TraceCleanupFailure("Bounded LRU cache cleanup reporting failed: {0}", combined);
        }
    }

    private static void TraceCleanupFailure(string message, Exception failure)
    {
        try
        {
            System.Diagnostics.Trace.TraceError(message, failure);
        }
        catch
        {
            // Diagnostic listeners must not replace the cache operation's failure.
        }
    }

    public void Dispose()
    {
        List<TValue>? toDispose;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            toDispose = CollectEvictions();
        }
        var disposalFailure = DisposeValues(toDispose);
        if (disposalFailure is not null)
            throw disposalFailure;
    }

    internal readonly struct Lease : IDisposable
    {
        private readonly LeaseToken? _token;

        internal Lease(BoundedLruCache<TKey, TValue> owner, Entry entry, TValue value)
        {
            _token = new LeaseToken(owner, entry);
            Value = value;
        }

        internal TValue Value { get; }

        public readonly void Dispose() => _token?.Dispose();

        internal readonly LifetimeLease Detach() => _token?.Detach() ?? default;

        private sealed class LeaseToken
        {
            private const int Active = 0;
            private const int Detached = 1;
            private const int Released = 2;

            private readonly BoundedLruCache<TKey, TValue> _owner;
            private readonly Entry _entry;
            private int _state;

            internal LeaseToken(BoundedLruCache<TKey, TValue> owner, Entry entry)
            {
                _owner = owner;
                _entry = entry;
            }

            internal void Dispose()
            {
                if (Interlocked.CompareExchange(ref _state, Released, Active) == Active)
                    _owner.Release(_entry);
            }

            internal LifetimeLease Detach()
            {
                return Interlocked.CompareExchange(ref _state, Detached, Active) == Active
                    ? new LifetimeLease(_owner, _entry)
                    : default;
            }
        }
    }

    internal sealed class Entry
    {
        private int _loaded;
        private readonly Func<TValue> _valueFactory;
        private TValue? _value;
        private Exception? _loadException;
        private bool _loading;
        private bool _retired;
        private TValue? _ready;

        internal Entry(TKey key, Func<TValue> valueFactory)
        {
            Key = key;
            _valueFactory = valueFactory;
        }

        internal TKey Key { get; }
        internal int LeaseCount { get; set; }
        internal LinkedListNode<Entry>? Node { get; set; }
        internal SegmentReaderCacheResourceUsage Resources { get; set; }
        internal bool Retired { get => Volatile.Read(ref _retired); set => Volatile.Write(ref _retired, value); }

        /// <summary>The value, once it is loaded and weighed. From then on a lease needs no more than a count.</summary>
        internal TValue? Ready { get => Volatile.Read(ref _ready); set => Volatile.Write(ref _ready, value); }

        internal bool DisposalStarted { get; set; }

        internal bool MarkLoaded() => Interlocked.Exchange(ref _loaded, 1) == 0;

        internal TValue GetValue()
        {
            lock (this)
            {
                while (_loading)
                    Monitor.Wait(this);
                if (_value is not null)
                    return _value;
                if (_loadException is not null)
                    throw new InvalidOperationException("The cached value failed to load.", _loadException);
                _loading = true;
            }

            try
            {
                var value = _valueFactory();
                lock (this)
                {
                    _value = value;
                    _loading = false;
                    Monitor.PulseAll(this);
                    return value;
                }
            }
            catch (Exception ex)
            {
                lock (this)
                {
                    _loadException = ex;
                    _loading = false;
                    Monitor.PulseAll(this);
                }
                throw;
            }
        }

        internal bool TryGetCreated([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TValue? value)
        {
            lock (this)
            {
                value = _value;
                return value is not null;
            }
        }
    }
}
