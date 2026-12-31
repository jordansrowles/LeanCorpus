using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Core.Diagnostics;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Storage;

namespace Rowles.LeanCorpus.Server.Core.Operations;

/// <summary>
/// Tracks long-running operations: queues them in arrival order, runs each in the background within a concurrency
/// budget and one at a time per target, persists every state change, and reports operations a restart interrupted as
/// failed rather than losing them.
/// </summary>
/// <remarks>
/// An operation names one or more scheduling keys, normally the physical identities of the indexes it touches. A queued
/// operation starts only when every key is free and no earlier queued operation is waiting for one of them, so work on
/// one target keeps its arrival order while other targets keep making progress. Waiting operations hold no worker slot.
/// </remarks>
internal sealed class OperationRegistry : IDisposable
{
    private const string FileName = "operations.json";
    private const int FormatVersion = 1;
    private static readonly ApiFailure Interrupted = new(ApiFailureCodes.OperationInterrupted, "The server stopped before the operation finished. Check the target, then start the operation again.", Retryable: true);
    private readonly string _path;
    private readonly OperationLimits _limits;
    private readonly Dictionary<string, OperationEntry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<QueuedOperation> _queue = new();
    private readonly HashSet<string> _busyKeys = new(StringComparer.Ordinal);
    private readonly Lock _schedule = new();
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeProvider _time;
    private int _running;
    private bool _drained;

    /// <summary>Receives the cause of a failed operation. It must not throw.</summary>
    internal Action<ServerFault>? Faulted { private get; set; }

    private OperationRegistry(string dataRoot, OperationLimits limits, TimeProvider time)
    {
        _path = Path.Combine(dataRoot, FileName);
        _limits = limits;
        _time = time;
    }

    /// <summary>Loads retained operations; any that were still queued or running are recorded as interrupted.</summary>
    internal static async ValueTask<OperationRegistry> OpenAsync(string dataRoot, OperationLimits limits, TimeProvider time, CancellationToken cancellationToken)
    {
        OperationRegistry registry = new(dataRoot, limits, time);
        if (!File.Exists(registry._path))
            return registry;
        OperationStoreFile? stored;
        try
        {
            await using FileStream stream = File.OpenRead(registry._path);
            stored = await JsonSerializer.DeserializeAsync(stream, RegistryJsonSerialiserContext.Default.OperationStoreFile, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The operation registry contains invalid JSON.", exception);
        }
        if (stored is null || stored.FormatVersion != FormatVersion)
            throw new InvalidDataException($"The operation registry format version is not supported. Expected {FormatVersion}.");

        bool interrupted = false;
        foreach (OperationStatus status in stored.Operations)
        {
            OperationStatus loaded = status;
            if (!status.IsTerminal)
            {
                interrupted = true;
                loaded = status with { State = OperationState.Failed, CompletedUtc = time.GetUtcNow(), Failure = Interrupted };
            }
            registry._entries[loaded.OperationId] = new OperationEntry(loaded);
        }
        if (interrupted)
            await registry.PersistAsync(CancellationToken.None).ConfigureAwait(false);
        return registry;
    }

    /// <summary>Gets how many operations are waiting for a worker or a target.</summary>
    internal int QueuedCount
    {
        get
        {
            lock (_schedule)
                return _queue.Count;
        }
    }

    /// <summary>Accepts an operation scheduled on <paramref name="target"/> alone.</summary>
    internal ValueTask<OperationStatus> StartAsync(OperationType type, string target, OperationContext context, Func<OperationRun, CancellationToken, Task<JsonElement?>> work)
        => StartAsync(type, target, [target], context, work);

    /// <summary>Accepts an operation and starts it in the background once a worker and all of its keys are free.</summary>
    /// <param name="type">What the operation does.</param>
    /// <param name="target">The index or backup name reported to callers.</param>
    /// <param name="keys">The scheduling keys; operations sharing a key run one at a time, in arrival order.</param>
    /// <param name="context">The caller's context, kept for the work and its audit.</param>
    /// <param name="work">The work; returns the result to publish.</param>
    /// <exception cref="LocalExecutionException">
    /// The queue is full, or the operation could not be recorded; both failures are retryable and the operation is
    /// not kept, so it never runs.
    /// </exception>
    internal async ValueTask<OperationStatus> StartAsync(OperationType type, string target, IReadOnlyList<string> keys, OperationContext context, Func<OperationRun, CancellationToken, Task<JsonElement?>> work)
    {
        ArgumentOutOfRangeException.ThrowIfZero(keys.Count);
        OperationEntry entry = new(new OperationStatus(Guid.NewGuid().ToString("N"), type, target, context.Caller.SubjectId, OperationState.Queued, _time.GetUtcNow()));
        QueuedOperation queued = new(entry, keys, context, work);
        lock (_schedule)
        {
            ObjectDisposedException.ThrowIf(_shutdown.IsCancellationRequested, this);
            if (_queue.Count >= _limits.MaximumQueued)
                throw QueueFull($"{_queue.Count} operations are already waiting.");
            int waitingOnTarget = _queue.Count(queued => queued.Keys.Any(keys.Contains));
            if (waitingOnTarget >= _limits.MaximumQueuedPerTarget)
                throw QueueFull($"{waitingOnTarget} operations are already waiting for '{target}'.");
            lock (_entries)
            {
                _entries[entry.Status.OperationId] = entry;
                Trim();
            }
            _queue.AddLast(queued);
        }
        try
        {
            await PersistAsync(CancellationToken.None).ConfigureAwait(false);
            lock (_schedule)
                queued.Recorded = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An operation the store could not record is withdrawn, so a retry cannot run the same work twice.
            lock (_schedule)
            {
                Remove(entry);
                lock (_entries)
                    _entries.Remove(entry.Status.OperationId);
            }
            Report(entry, queued.Context, exception);
            throw new LocalExecutionException(new ApiFailure(
                ApiFailureCodes.OperationStoreUnavailable,
                "The operation could not be recorded, so it was not started. Retry once the data root is writable.",
                Retryable: true));
        }
        Dispatch();
        return entry.Status;
    }

    internal OperationStatus? Find(string operationId)
    {
        lock (_entries)
            return _entries.TryGetValue(operationId, out OperationEntry? entry) ? entry.Status : null;
    }

    internal IReadOnlyList<OperationStatus> List()
    {
        lock (_entries)
            return _entries.Values.Select(entry => entry.Status).OrderByDescending(status => status.CreatedUtc).ToArray();
    }

    /// <summary>
    /// Requests cancellation of a queued or running operation; a finished one is returned unchanged. A queued operation
    /// leaves the queue at once, so it never takes a worker.
    /// </summary>
    internal async ValueTask<OperationStatus?> CancelAsync(string operationId)
    {
        OperationEntry? entry;
        lock (_entries)
            _entries.TryGetValue(operationId, out entry);
        if (entry is null)
            return null;
        if (!entry.TryUpdate(status => status.IsTerminal ? null : status with { State = OperationState.Cancelling }))
            return entry.Status;
        // Snapshot before cancelling: the operation can finish as soon as the token fires.
        OperationStatus requested = entry.Status;
        bool dequeued;
        lock (_schedule)
            dequeued = Remove(entry);
        // Cancel before recording anything: a failed write must never leave the work running while it reports
        // Cancelling. Completion records the final state.
        await entry.Cancellation.CancelAsync().ConfigureAwait(false);
        if (dequeued)
        {
            await CompleteAsync(entry, OperationState.Cancelled, null, null).ConfigureAwait(false);
            Dispatch();
        }
        else
        {
            await PersistQuietlyAsync().ConfigureAwait(false);
        }
        return requested;
    }

    /// <summary>Streams an operation's state; see <c>IOperationService.WatchOperationAsync</c>.</summary>
    internal IAsyncEnumerable<OperationStatus>? Watch(string operationId, CancellationToken cancellationToken)
    {
        OperationEntry? entry;
        lock (_entries)
            _entries.TryGetValue(operationId, out entry);
        return entry is null ? null : entry.WatchAsync(cancellationToken);
    }

    /// <summary>
    /// Stops accepting operations, records queued ones as interrupted, cancels running ones and waits for them to stop.
    /// </summary>
    /// <exception cref="TimeoutException">
    /// Work is still running after <paramref name="timeout"/>. Cancellation stays requested and the work keeps its
    /// resources; call again to keep waiting for the same work.
    /// </exception>
    internal void Shutdown(TimeSpan timeout)
    {
        if (_drained)
            return;
        QueuedOperation[] abandoned;
        Task[] running;
        lock (_schedule)
        {
            abandoned = [.. _queue];
            _queue.Clear();
            _shutdown.Cancel();
            lock (_entries)
                running = _entries.Values.Select(entry => entry.Execution).OfType<Task>().Where(task => !task.IsCompleted).ToArray();
        }
        foreach (QueuedOperation queued in abandoned)
            CompleteAsync(queued.Entry, OperationState.Failed, null, Interrupted).AsTask().GetAwaiter().GetResult();
        // The work observes cancellation at its next safe point; an offline step finishes first.
        if (!Task.WaitAll(running, timeout))
            throw new TimeoutException("Background operations are still stopping. They keep their indexes until they finish; retry shutdown to keep waiting.");
        _drained = true;
    }

    /// <summary>Releases the shutdown signal once <see cref="Shutdown"/> has drained every operation.</summary>
    public void Dispose()
    {
        // Work still running after a shutdown timeout keeps observing the signal, so it is left undisposed.
        if (_drained)
            _shutdown.Dispose();
    }

    /// <summary>Starts every queued operation that can run now, earliest first.</summary>
    private void Dispatch()
    {
        lock (_schedule)
        {
            if (_shutdown.IsCancellationRequested)
                return;
            // Keys an earlier queued operation is waiting for: a later one must not overtake it on that target.
            HashSet<string> claimed = new(StringComparer.Ordinal);
            for (LinkedListNode<QueuedOperation>? node = _queue.First; node is not null && _running < _limits.MaximumConcurrent;)
            {
                LinkedListNode<QueuedOperation>? next = node.Next;
                QueuedOperation queued = node.Value;
                // An operation not yet recorded keeps its place but never starts, so a failed record can withdraw it.
                if (!queued.Recorded || queued.Keys.Any(key => _busyKeys.Contains(key) || claimed.Contains(key)))
                {
                    claimed.UnionWith(queued.Keys);
                }
                else
                {
                    _queue.Remove(node);
                    _busyKeys.UnionWith(queued.Keys);
                    _running++;
                    // Started under the lock, so a concurrent shutdown always sees the task it has to wait for. The
                    // worker does not inherit the dispatching caller's ambient state, such as an invocation scope: it
                    // acts for the context the operation was accepted with.
                    using (ExecutionContext.SuppressFlow())
                        queued.Entry.Execution = Task.Run(() => ExecuteAsync(queued), CancellationToken.None);
                }
                node = next;
            }
        }
    }

    private async Task ExecuteAsync(QueuedOperation queued)
    {
        OperationEntry entry = queued.Entry;
        try
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token, _shutdown.Token);
            await RunAsync(entry, queued, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_schedule)
            {
                _busyKeys.ExceptWith(queued.Keys);
                _running--;
            }
            Dispatch();
        }
    }

    private async Task RunAsync(OperationEntry entry, QueuedOperation queued, CancellationToken token)
    {
        try
        {
            if (entry.TryUpdate(status => status.State == OperationState.Queued ? status with { State = OperationState.Running, StartedUtc = _time.GetUtcNow() } : null))
                await PersistAsync(CancellationToken.None).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            JsonElement? result = await queued.Work(new OperationRun(entry, queued.Context, _time), token).ConfigureAwait(false);
            await CompleteAsync(entry, OperationState.Succeeded, result, null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            await CompleteAsync(entry, OperationState.Failed, null, Interrupted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested)
        {
            await CompleteAsync(entry, OperationState.Cancelled, null, null).ConfigureAwait(false);
        }
        catch (LocalExecutionException exception)
        {
            await CompleteAsync(entry, OperationState.Failed, exception.Result, exception.Failure).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Report(entry, queued.Context, exception);
            ApiFailure failure = StorageFailure.Is(exception)
                ? StorageFailure.From(exception)
                : new ApiFailure(ApiFailureCodes.OperationFailed, "The operation failed unexpectedly. The server log has the details.");
            await CompleteAsync(entry, OperationState.Failed, null, failure).ConfigureAwait(false);
        }
    }

    private void Report(OperationEntry entry, OperationContext context, Exception exception) =>
        Faulted?.Invoke(new ServerFault(context.RequestId, entry.Status.OperationId, context.Operation, exception));

    private async ValueTask CompleteAsync(OperationEntry entry, OperationState state, JsonElement? result, ApiFailure? failure)
    {
        if (!entry.TryUpdate(status => status with { State = state, CompletedUtc = _time.GetUtcNow(), Result = result, Failure = failure }))
            return;
        ServerMetrics.CompletedOperations.Add(1,
            new KeyValuePair<string, object?>("type", Enum.IsDefined(entry.Status.Type) ? entry.Status.Type.ToString() : "other"),
            new KeyValuePair<string, object?>("state", Enum.IsDefined(state) ? state.ToString() : "other"));
        await PersistQuietlyAsync().ConfigureAwait(false);
    }

    /// <summary>Removes a still-queued operation. Callers hold the schedule lock.</summary>
    private bool Remove(OperationEntry entry)
    {
        for (LinkedListNode<QueuedOperation>? node = _queue.First; node is not null; node = node.Next)
        {
            if (ReferenceEquals(node.Value.Entry, entry))
            {
                _queue.Remove(node);
                return true;
            }
        }
        return false;
    }

    private static LocalExecutionException QueueFull(string detail) =>
        new(new ApiFailure(ApiFailureCodes.OperationQueueFull, $"The operation queue is full: {detail} Retry once some have finished.", Retryable: true));

    /// <summary>Drops the oldest finished operations beyond the retention limit. Callers hold the entries lock.</summary>
    private void Trim()
    {
        int excess = _entries.Count - _limits.MaximumRetained;
        if (excess <= 0)
            return;
        foreach (OperationEntry stale in _entries.Values.Where(entry => entry.Status.IsTerminal).OrderBy(entry => entry.Status.CreatedUtc).Take(excess).ToArray())
            _entries.Remove(stale.Status.OperationId);
    }

    private Exception? _failNextPersist;

    /// <summary>When set, the next persist throws this instead of writing; tests use it to simulate a failing disk.</summary>
    internal Exception? FailNextPersistForTesting
    {
        get => Volatile.Read(ref _failNextPersist);
        set => Volatile.Write(ref _failNextPersist, value);
    }

    /// <summary>Records the current state, leaving it in memory only if the store cannot be written.</summary>
    private async ValueTask PersistQuietlyAsync()
    {
        try
        {
            await PersistAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The in-memory state stays truthful; the next successful save records it.
        }
    }

    private async ValueTask PersistAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _failNextPersist, null) is { } simulated)
            throw simulated;
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        string temporary = Path.Combine(Path.GetDirectoryName(_path)!, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            OperationStatus[] snapshot;
            lock (_entries)
                snapshot = _entries.Values.Select(entry => entry.Status with { Progress = entry.Status.IsTerminal ? entry.Status.Progress : null }).ToArray();
            await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                await JsonSerializer.SerializeAsync(stream, new OperationStoreFile(FormatVersion, snapshot), RegistryJsonSerialiserContext.Default.OperationStoreFile, cancellationToken).ConfigureAwait(false);
            Storage.StateFile.Replace(temporary, _path);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
            _persistLock.Release();
        }
    }

    /// <summary>An accepted operation waiting for a worker and its keys.</summary>
    private sealed record QueuedOperation(OperationEntry Entry, IReadOnlyList<string> Keys, OperationContext Context, Func<OperationRun, CancellationToken, Task<JsonElement?>> Work)
    {
        /// <summary>Whether <c>operations.json</c> holds the operation, so it may start. Read and written under the schedule lock.</summary>
        internal bool Recorded { get; set; }
    }
}
