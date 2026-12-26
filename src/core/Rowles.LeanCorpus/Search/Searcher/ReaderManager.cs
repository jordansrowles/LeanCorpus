using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Owns an immutable, reference-counted reader and swaps in replacements produced by a caller-supplied refresh function.
/// </summary>
/// <typeparam name="TReader">The disposable reader type managed by this instance.</typeparam>
public sealed class ReaderManager<TReader> : IDisposable
    where TReader : class, IDisposable
{
    private readonly Func<TReader, TReader?> _refreshFactory;
    private readonly TimeSpan _refreshInterval;
    private readonly Lock _lock = new();
    private readonly Lock _refreshLock = new();
    // Readers that a refresh is closing without a lock. Disposal waits for them. Guarded by _lock.
    private readonly List<ClosingReader> _closing = [];
    private bool _closed;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<ReaderRef> _readers = [];
    private volatile ReaderRef _current;
    private int _disposed;
    private long _refreshes;
    private long _refreshFailures;
    private long _disposedReaders;
    private int _backgroundRefreshes;
    private long _consecutiveFailures;
    private long _lastRefreshErrorAtTicks;
    private volatile Exception? _lastRefreshError;
    private readonly Task _refreshLoop;

    /// <summary>
    /// Initialises a reader manager and starts its background refresh loop.
    /// </summary>
    /// <param name="openFactory">Creates the initial reader.</param>
    /// <param name="refreshFactory">Returns a replacement reader, or <c>null</c> when the current reader is still current.</param>
    /// <param name="refreshInterval">The background refresh interval.</param>
    public ReaderManager(Func<TReader> openFactory, Func<TReader, TReader?> refreshFactory, TimeSpan? refreshInterval = null)
        : this(openFactory, refreshFactory, refreshInterval, TaskScheduler.Default)
    {
    }

    internal ReaderManager(
        Func<TReader> openFactory,
        Func<TReader, TReader?> refreshFactory,
        TimeSpan? refreshInterval,
        TaskScheduler refreshScheduler)
    {
        ArgumentNullException.ThrowIfNull(openFactory);
        ArgumentNullException.ThrowIfNull(refreshFactory);
        _refreshFactory = refreshFactory;
        _refreshInterval = refreshInterval ?? TimeSpan.FromSeconds(1);
        if (_refreshInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(refreshInterval));

        var reader = openFactory() ?? throw new InvalidOperationException("The reader factory returned null.");
        _current = new ReaderRef(reader, this);
        _readers.Add(_current);
        var cancellationToken = _cts.Token;
        _refreshLoop = Task.Factory.StartNew(
            () => RefreshLoop(cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            refreshScheduler).Unwrap();
    }

    /// <summary>Whether the background loop still checks for new readers.</summary>
    internal bool IsRefreshing => !_refreshLoop.IsCompleted;

    /// <summary>Gets the most recent refresh exception, or <c>null</c> when none has failed.</summary>
    public Exception? LastRefreshError => _lastRefreshError;

    /// <summary>Gets the UTC time at which the most recent refresh exception was recorded.</summary>
    public DateTime? LastRefreshErrorAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastRefreshErrorAtTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>Gets the number of consecutive failed refreshes.</summary>
    public long ConsecutiveRefreshFailures => Interlocked.Read(ref _consecutiveFailures);

    /// <summary>Raised when the refresh factory fails.</summary>
    public event EventHandler<ReaderRefreshFailedEventArgs>? RefreshFailed;

    /// <summary>Acquires the current reader until the returned lease is disposed.</summary>
    public ReaderLease<TReader> AcquireLease()
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var current = _current;
            if (current.TryAcquire())
                return new ReaderLease<TReader>(current.Reader, new LifetimeLease(current, current));
            Thread.Yield();
        }
    }

    /// <summary>Acquires the current reader and requires the caller to release it explicitly.</summary>
    public TReader Acquire()
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var current = _current;
            if (current.TryAcquire())
                return current.Reader;
            Thread.Yield();
        }
    }

    /// <summary>Releases a reader acquired through <see cref="Acquire"/>.</summary>
    public void Release(TReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ReaderRef? held;
        lock (_lock)
            held = _readers.Find(candidate => ReferenceEquals(candidate.Reader, reader));
        held?.ReleaseLease();
    }

    /// <summary>Acquires a reader matching the supplied predicate, or returns <c>false</c> when none is retained.</summary>
    public bool TryAcquire(Func<TReader, bool> predicate, out ReaderLease<TReader> lease)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ReaderRef newest;
        do
        {
            ReaderRef[] readers;
            lock (_lock)
            {
                newest = _current;
                readers = [.. _readers];
            }

            for (int i = readers.Length - 1; i >= 0; i--)
            {
                var candidate = readers[i];
                if (!candidate.TryAcquire(allowRetired: true))
                    continue;
                bool matches;
                try { matches = predicate(candidate.Reader); }
                catch
                {
                    candidate.ReleaseLease();
                    throw;
                }
                if (!matches)
                {
                    candidate.ReleaseLease();
                    continue;
                }
                lease = new ReaderLease<TReader>(candidate.Reader, new LifetimeLease(candidate, candidate));
                return true;
            }
        }
        // A refresh may have closed these readers and published one that matches.
        while (!ReferenceEquals(newest, _current));

        lease = default;
        return false;
    }

    /// <summary>Attempts one synchronous refresh and returns whether a replacement was published.</summary>
    public bool MaybeRefresh()
        => TryRefresh(background: false);

    internal bool ConsumeBackgroundRefreshes()
        => Interlocked.Exchange(ref _backgroundRefreshes, 0) != 0;

    private bool TryRefresh(bool background)
    {
        // Closing a searcher waits for its file check, whose damage callback may use this manager. So may the event's
        // subscribers. Both therefore happen while no lock is held.
        bool refreshed = TryRefresh(background, out var unused, out var failure);
        try
        {
            unused?.Reader.Retire();
        }
        catch (Exception ex) when (IsRefreshFailure(ex))
        {
            failure = RecordRefreshFailure(ex);
        }
        finally
        {
            if (unused is not null)
            {
                lock (_lock)
                    _closing.Remove(unused);
                unused.Done.Set();
            }
        }

        if (failure is not null)
            ReportRefreshFailure(failure);
        return refreshed;
    }

    private bool TryRefresh(bool background, out ClosingReader? unused, out ReaderRefreshFailedEventArgs? failure)
    {
        unused = null;
        failure = null;
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_refreshLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            try
            {
                var current = _current;
                var replacement = _refreshFactory(current.Reader);
                if (replacement is null || ReferenceEquals(replacement, current.Reader))
                {
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                    return false;
                }

                var next = new ReaderRef(replacement, this);
                lock (_lock)
                {
                    _readers.Add(next);
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        // Disposal is waiting for the refresh lock and closes this reader with the others, unless the
                        // refresh factory itself disposed the manager.
                        if (_closed)
                            unused = StartClosing(next);
                        return false;
                    }

                    _current = next;
                    unused = StartClosing(current);
                }

                Interlocked.Increment(ref _refreshes);
                if (background)
                    Interlocked.Exchange(ref _backgroundRefreshes, 1);
                Interlocked.Exchange(ref _consecutiveFailures, 0);
                return true;
            }
            catch (Exception ex) when (IsRefreshFailure(ex))
            {
                failure = RecordRefreshFailure(ex);
                return false;
            }
        }
    }

    /// <summary>Checks for a replacement asynchronously.</summary>
    public Task<bool> MaybeRefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(MaybeRefresh());
    }

    /// <summary>Gets current reader and refresh counters.</summary>
    public ReaderManagerDiagnostics GetDiagnostics()
    {
        lock (_lock)
        {
            int activeReaders = _readers.Count(static reader => !reader.IsRetired);
            int activeLeases = _readers.Sum(static reader => reader.LeaseCount);
            return new ReaderManagerDiagnostics(activeReaders, activeLeases,
                Interlocked.Read(ref _refreshes), Interlocked.Read(ref _refreshFailures),
                Interlocked.Read(ref _disposedReaders));
        }
    }

    internal (int Generation, int Retired) GetLifecycleSnapshot(Func<TReader, int> generation)
    {
        lock (_lock)
            return (generation(_current.Reader), _readers.Count(static reader => reader.IsRetired));
    }

    /// <summary>Stops refreshes and retires all readers.</summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
            return;

        _cts.Cancel();
        // A cancelled delay's continuation may still be queued on a busy ThreadPool.
        // Drain executing refreshes instead of waiting for that idle continuation.
        // TryRefresh uses this same lock and rejects work once disposal has begun.
        ReaderRef[] readers;
        ClosingReader[] closing;
        lock (_refreshLock)
        {
            _cts.Dispose();
            lock (_lock)
            {
                readers = [.. _readers];
                closing = [.. _closing];
                _closed = true;
            }
        }

        foreach (var reader in readers)
            reader.Retire();

        // Closing a searcher waits for its file check. If this is that check's damage callback, it must not wait in turn.
        if (Index.FileContentChecker.IsCheckThread)
            return;
        foreach (var reader in closing)
        {
            if (reader.Thread != Thread.CurrentThread)
                reader.Done.Wait(CancellationToken.None);
        }
    }

    // Called with _lock held.
    private ClosingReader StartClosing(ReaderRef reader)
    {
        var closing = new ClosingReader(reader, Thread.CurrentThread, new ManualResetEventSlim());
        _closing.Add(closing);
        return closing;
    }

    private sealed record ClosingReader(ReaderRef Reader, Thread Thread, ManualResetEventSlim Done);

    /// <summary>
    /// Whether a refresh reports <paramref name="exception"/> instead of throwing it. A searcher that
    /// fails to close throws every failure in one <see cref="AggregateException"/>.
    /// </summary>
    private static bool IsRefreshFailure(Exception exception)
        => exception is IOException or InvalidDataException or UnauthorizedAccessException
            || (exception is AggregateException aggregate && aggregate.InnerExceptions.All(IsRefreshFailure));

    private async Task RefreshLoop(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await DelayAsync(_refreshInterval, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    break;
                try
                {
                    TryRefresh(background: true);
                }
                catch (Exception ex) when (Volatile.Read(ref _disposed) == 0)
                {
                    // Nobody observes this task, so an exception here would end every later refresh in silence.
                    ReportRefreshFailure(RecordRefreshFailure(ex));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0) { }
    }

    /// <summary>Waits for any length of time. One timer can only wait for about 49 days.</summary>
    private static async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        TimeSpan longest = TimeSpan.FromDays(40);
        for (; delay > longest; delay -= longest)
            await Task.Delay(longest, cancellationToken).ConfigureAwait(false);
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private ReaderRefreshFailedEventArgs RecordRefreshFailure(Exception exception)
    {
        _lastRefreshError = exception;
        Interlocked.Exchange(ref _lastRefreshErrorAtTicks, DateTime.UtcNow.Ticks);
        Interlocked.Increment(ref _refreshFailures);
        return new ReaderRefreshFailedEventArgs(exception, Interlocked.Increment(ref _consecutiveFailures));
    }

    private void ReportRefreshFailure(ReaderRefreshFailedEventArgs failure)
    {
        try { RefreshFailed?.Invoke(this, failure); }
        catch (Exception subscriberException)
        {
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(subscriberException, "reader-refresh-failed event subscriber");
        }
    }

    private sealed class ReaderRef : ILifetimeLeaseOwner
    {
        private readonly ReaderManager<TReader> _owner;
        private int _refCount = 1;
        private int _retired;

        internal ReaderRef(TReader reader, ReaderManager<TReader> owner)
        {
            Reader = reader;
            _owner = owner;
        }

        internal TReader Reader { get; }
        internal bool IsRetired => Volatile.Read(ref _retired) != 0;
        internal int LeaseCount => Math.Max(0, Volatile.Read(ref _refCount) - (IsRetired ? 0 : 1));

        void ILifetimeLeaseOwner.ReleaseLease(object token) => ReleaseLease();

        internal bool TryAcquire(bool allowRetired = false)
        {
            int current;
            do
            {
                current = Volatile.Read(ref _refCount);
                if (current <= 0 || (!allowRetired && IsRetired))
                    return false;
            }
            while (Interlocked.CompareExchange(ref _refCount, current + 1, current) != current);
            return true;
        }

        internal void ReleaseLease()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                DisposeReader();
        }

        internal void Retire()
        {
            if (Interlocked.Exchange(ref _retired, 1) == 0)
                ReleaseLease();
        }

        private void DisposeReader()
        {
            try
            {
                Reader.Dispose();
                Interlocked.Increment(ref _owner._disposedReaders);
            }
            finally
            {
                lock (_owner._lock)
                    _owner._readers.Remove(this);
            }
        }
    }
}
