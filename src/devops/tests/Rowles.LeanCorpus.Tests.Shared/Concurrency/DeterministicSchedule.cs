namespace Rowles.LeanCorpus.Tests.Shared.Concurrency;

/// <summary>One schedule per owner. Operation names identify work across thread changes.</summary>
internal sealed class DeterministicSchedule<T>(object owner, TimeSpan timeout) : IAsyncDisposable where T : struct, Enum
{
    internal readonly record struct HitId(T Point, int Occurrence = 1, long Operation = 0)
    {
        internal bool ManualRelease { get; init; }
    }
    private readonly object _gate = new();
    private readonly Dictionary<(T, long), int> _counts = [];
    private readonly Dictionary<HitId, TaskCompletionSource> _signals = [];
    private readonly Dictionary<HitId, HitId> _waits = [];
    private readonly Dictionary<HitId, Exception> _faults = [];
    private readonly Queue<HitId> _recent = new();
    private readonly List<Task> _workers = [];
    private readonly TaskCompletionSource _drained = NewSignal();
    private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();
    private bool _closed;
    private int _active;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource Signal(HitId id)
    {
        if (id.Occurrence < 1)
            throw new ArgumentOutOfRangeException(nameof(id));
        if (!_signals.TryGetValue(id, out var signal))
            _signals.Add(id, signal = NewSignal());
        return signal;
    }

    internal int Count(T point, long operation = 0)
    {
        lock (_gate)
            return _counts.GetValueOrDefault((point, operation));
    }

    // Keep each explicit release distinct from both the hit and other occurrences.
    internal void Pause(HitId id) => PauseUntil(id, id with { ManualRelease = true });

    internal void Resume(HitId id) => Release(id with { ManualRelease = true });

    internal void PauseUntil(HitId pause, HitId release, string? heldLock = null, string? requiredLock = null)
    {
        lock (_gate)
        {
            if (heldLock is not null && heldLock == requiredLock)
                throw new InvalidOperationException($"Release requires held lock {heldLock}.");
            var next = release;
            while (next != pause && _waits.TryGetValue(next, out var successor))
                next = successor;
            if (next == pause)
                throw new InvalidOperationException("Cyclic schedule.");
            Signal(pause);
            var signal = Signal(release);
            if (!release.ManualRelease && _counts.GetValueOrDefault((release.Point, release.Operation)) >= release.Occurrence)
                signal.TrySetResult();
            _waits.Add(pause, release);
        }
    }

    internal void Inject(HitId id, Exception fault, IReadOnlySet<T> allowed)
    {
        if (!allowed.Contains(id.Point))
            throw new InvalidOperationException("Unsafe fault boundary.");
        lock (_gate)
            _faults.Add(id, fault);
    }

    internal void Track(Task worker)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _workers.Add(worker);
        }
    }

    internal void Release(HitId id)
    {
        lock (_gate)
            Signal(id).TrySetResult();
    }

    internal Task WaitAsync(HitId id, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!id.ManualRelease && id.Occurrence > 0 && _counts.GetValueOrDefault((id.Point, id.Operation)) >= id.Occurrence)
                return Task.CompletedTask;
            return AwaitSignalAsync(Signal(id).Task, id.ToString(), cancellationToken);
        }
    }

    private async Task AwaitSignalAsync(Task task, string expected, CancellationToken token, bool synchronous = false)
    {
        token.ThrowIfCancellationRequested();
        var remaining = timeout - System.Diagnostics.Stopwatch.GetElapsedTime(_start);
        try
        {
            var limit = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            if (synchronous)
            {
                // A dedicated worker must be able to resume even when every pool thread is waiting for a worker.
                if (!task.Wait(limit, token))
                    throw new TimeoutException();
            }
            else
                await task.WaitAsync(limit, token).ConfigureAwait(false);
        }
        catch (TimeoutException ex) when (!task.IsCompleted)
        {
            lock (_gate)
                throw new TimeoutException($"Expected {expected}. Recent hits {string.Join(", ", _recent)}. Active callbacks {_active}, outstanding workers {_workers.Count(w => !w.IsCompleted)}, faults {_workers.Count(w => w.IsFaulted)}.", ex);
        }
    }

    internal void Hit(object source, T point, long operation = 0, CancellationToken token = default)
        => HitCoreAsync(source, point, operation, token, synchronous: true).GetAwaiter().GetResult();

    internal ValueTask HitAsync(object source, T point, long operation = 0, CancellationToken token = default)
        => HitCoreAsync(source, point, operation, token, synchronous: false);

    private async ValueTask HitCoreAsync(object source, T point, long operation, CancellationToken token, bool synchronous)
    {
        HitId release;
        Task wait;
        lock (_gate)
        {
            if (_closed || !ReferenceEquals(source, owner))
                return;
            var key = (point, operation);
            int number = _counts[key] = _counts.GetValueOrDefault(key) + 1;
            var id = new HitId(point, number, operation);
            if (_recent.Count == 32)
                _recent.Dequeue();
            _recent.Enqueue(id);
            if (_signals.TryGetValue(id, out var reached))
                reached.TrySetResult();
            if (_faults.TryGetValue(id, out var fault))
                throw fault;
            if (!_waits.TryGetValue(id, out release))
                return;
            wait = Signal(release).Task;
            _active++;
        }

        try
        {
            await AwaitSignalAsync(wait, release.ToString(), token, synchronous).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
                if (--_active == 0 && _closed)
                    _drained.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task drain;
        lock (_gate)
        {
            _closed = true;
            foreach (var signal in _signals.Values)
                signal.TrySetResult();
            if (_active == 0)
                _drained.TrySetResult();
            drain = Task.WhenAll(_workers.Append(_drained.Task));
        }
        await AwaitSignalAsync(drain, "worker drainage", CancellationToken.None).ConfigureAwait(false);
    }
}
