using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Storage;

namespace Rowles.LeanCorpus.Server.Core.Operations;

/// <summary>
/// Tracks long-running operations: runs each in the background within a concurrency budget and one at a time per
/// target, persists every state change, and reports operations a restart interrupted as failed rather than losing them.
/// </summary>
internal sealed class OperationRegistry : IDisposable
{
    private const string FileName = "operations.json";
    private const int FormatVersion = 1;
    private readonly string _path;
    private readonly int _retained;
    private readonly SemaphoreSlim _slots;
    private readonly Dictionary<string, SemaphoreSlim> _targets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OperationEntry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeProvider _time;
    private bool _drained;

    private OperationRegistry(string dataRoot, int maximumConcurrent, int retained, TimeProvider time)
    {
        _path = Path.Combine(dataRoot, FileName);
        _slots = new SemaphoreSlim(maximumConcurrent, maximumConcurrent);
        _retained = retained;
        _time = time;
    }

    /// <summary>Loads retained operations; any that were still queued or running are recorded as interrupted.</summary>
    internal static async ValueTask<OperationRegistry> OpenAsync(string dataRoot, int maximumConcurrent, int retained, TimeProvider time, CancellationToken cancellationToken)
    {
        OperationRegistry registry = new(dataRoot, maximumConcurrent, retained, time);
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
                loaded = status with
                {
                    State = OperationState.Failed,
                    CompletedUtc = time.GetUtcNow(),
                    Failure = new ApiFailure("operation_interrupted", "The server stopped before the operation finished. Check the target, then start the operation again.", Retryable: true),
                };
            }
            registry._entries[loaded.OperationId] = new OperationEntry(loaded);
        }
        if (interrupted)
            await registry.PersistAsync(CancellationToken.None).ConfigureAwait(false);
        return registry;
    }

    /// <summary>Accepts an operation and starts it in the background once a slot and its target are free.</summary>
    /// <param name="type">What the operation does.</param>
    /// <param name="target">The index or backup it works on; operations on one target run one at a time.</param>
    /// <param name="context">The caller's context, kept for the work and its audit.</param>
    /// <param name="work">The work; returns the result to publish.</param>
    internal async ValueTask<OperationStatus> StartAsync(OperationType type, string target, OperationContext context, Func<OperationRun, CancellationToken, Task<JsonElement?>> work)
    {
        ObjectDisposedException.ThrowIf(_shutdown.IsCancellationRequested, this);
        OperationEntry entry = new(new OperationStatus(Guid.NewGuid().ToString("N"), type, target, context.Caller.SubjectId, OperationState.Queued, _time.GetUtcNow()));
        lock (_entries)
        {
            _entries[entry.Status.OperationId] = entry;
            Trim();
        }
        await PersistAsync(CancellationToken.None).ConfigureAwait(false);
        entry.Execution = Task.Run(() => RunAsync(entry, target, context, work), CancellationToken.None);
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

    /// <summary>Requests cancellation of a queued or running operation; a finished one is returned unchanged.</summary>
    internal async ValueTask<OperationStatus?> CancelAsync(string operationId)
    {
        OperationEntry? entry;
        lock (_entries)
            _entries.TryGetValue(operationId, out entry);
        if (entry is null)
            return null;
        if (!entry.TryUpdate(status => status.IsTerminal ? null : status with { State = OperationState.Cancelling }))
            return entry.Status;
        await PersistAsync(CancellationToken.None).ConfigureAwait(false);
        // Snapshot before cancelling: a queued operation can finish inline as the token fires.
        OperationStatus requested = entry.Status;
        entry.Cancellation.Cancel();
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

    /// <summary>Cancels every running operation and waits for it to stop; interrupted operations are recorded as failed.</summary>
    internal void Shutdown(TimeSpan timeout)
    {
        if (_shutdown.IsCancellationRequested)
            return;
        _shutdown.Cancel();
        Task[] running;
        lock (_entries)
            running = _entries.Values.Select(entry => entry.Execution).OfType<Task>().ToArray();
        // The work observes cancellation at its next safe point; an offline step finishes first.
        _drained = Task.WaitAll(running, timeout);
    }

    /// <summary>Releases the shutdown signal once <see cref="Shutdown"/> has drained every operation.</summary>
    public void Dispose()
    {
        // Work still running after a shutdown timeout keeps observing the signal, so it is left undisposed.
        if (_drained)
            _shutdown.Dispose();
    }

    private async Task RunAsync(OperationEntry entry, string target, OperationContext context, Func<OperationRun, CancellationToken, Task<JsonElement?>> work)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token, _shutdown.Token);
        CancellationToken token = linked.Token;
        try
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                SemaphoreSlim targetLock;
                lock (_targets)
                {
                    if (!_targets.TryGetValue(target, out targetLock!))
                        _targets[target] = targetLock = new SemaphoreSlim(1, 1);
                }
                await targetLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (entry.TryUpdate(status => status.State == OperationState.Queued ? status with { State = OperationState.Running, StartedUtc = _time.GetUtcNow() } : null))
                        await PersistAsync(CancellationToken.None).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    JsonElement? result = await work(new OperationRun(entry, context, _time), token).ConfigureAwait(false);
                    await CompleteAsync(entry, OperationState.Succeeded, result, null).ConfigureAwait(false);
                }
                finally
                {
                    targetLock.Release();
                }
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            await CompleteAsync(entry, OperationState.Failed, null,
                new ApiFailure("operation_interrupted", "The server stopped before the operation finished. Check the target, then start the operation again.", Retryable: true)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested)
        {
            await CompleteAsync(entry, OperationState.Cancelled, null, null).ConfigureAwait(false);
        }
        catch (LocalExecutionException exception)
        {
            await CompleteAsync(entry, OperationState.Failed, null, exception.Failure).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await CompleteAsync(entry, OperationState.Failed, null, new ApiFailure("operation_failed", exception.Message)).ConfigureAwait(false);
        }
    }

    private async Task CompleteAsync(OperationEntry entry, OperationState state, JsonElement? result, ApiFailure? failure)
    {
        entry.TryUpdate(status => status with { State = state, CompletedUtc = _time.GetUtcNow(), Result = result, Failure = failure });
        Runtime.ServerMetrics.CompletedOperations.Add(1,
            new KeyValuePair<string, object?>("type", entry.Status.Type.ToString()),
            new KeyValuePair<string, object?>("state", state.ToString()));
        try
        {
            await PersistAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The in-memory state stays truthful; the next successful save records it.
        }
    }

    /// <summary>Drops the oldest finished operations beyond the retention limit. Callers hold the entries lock.</summary>
    private void Trim()
    {
        int excess = _entries.Count - _retained;
        if (excess <= 0)
            return;
        foreach (OperationEntry stale in _entries.Values.Where(entry => entry.Status.IsTerminal).OrderBy(entry => entry.Status.CreatedUtc).Take(excess).ToArray())
            _entries.Remove(stale.Status.OperationId);
    }

    private async ValueTask PersistAsync(CancellationToken cancellationToken)
    {
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        string temporary = Path.Combine(Path.GetDirectoryName(_path)!, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            OperationStatus[] snapshot;
            lock (_entries)
                snapshot = _entries.Values.Select(entry => entry.Status with { Progress = entry.Status.IsTerminal ? entry.Status.Progress : null }).ToArray();
            await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                await JsonSerializer.SerializeAsync(stream, new OperationStoreFile(FormatVersion, snapshot), RegistryJsonSerialiserContext.Default.OperationStoreFile, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
            _persistLock.Release();
        }
    }
}

/// <summary>The persisted operation registry.</summary>
internal sealed record OperationStoreFile(int FormatVersion, IReadOnlyList<OperationStatus> Operations);

/// <summary>One tracked operation: its latest state, the state changes so far and a signal for watchers.</summary>
internal sealed class OperationEntry(OperationStatus status)
{
    private readonly object _sync = new();
    private readonly List<OperationStatus> _transitions = [status];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _version;

    internal OperationStatus Status { get; private set; } = status;

    internal CancellationTokenSource Cancellation { get; } = new();

    internal Task? Execution { get; set; }

    /// <summary>Applies <paramref name="change"/>; a null result leaves the state alone. Returns whether it changed.</summary>
    internal bool TryUpdate(Func<OperationStatus, OperationStatus?> change)
    {
        TaskCompletionSource signal;
        lock (_sync)
        {
            OperationStatus? next = change(Status);
            if (next is null || Status.IsTerminal)
                return false;
            if (next.State != Status.State)
                _transitions.Add(next);
            Status = next;
            _version++;
            signal = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        signal.TrySetResult();
        return true;
    }

    internal void Report(OperationProgress progress) => TryUpdate(status => status with { Progress = progress });

    internal async IAsyncEnumerable<OperationStatus> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int seenTransitions = 0;
        long seenVersion = -1;
        while (true)
        {
            OperationStatus[] missed;
            OperationStatus current;
            long version;
            Task changed;
            lock (_sync)
            {
                // Every state change is replayed; progress within a state is coalesced to the latest report.
                missed = _transitions.Skip(seenTransitions).ToArray();
                seenTransitions = _transitions.Count;
                current = Status;
                version = _version;
                changed = _changed.Task;
            }
            foreach (OperationStatus transition in missed)
            {
                if (transition.State != current.State)
                    yield return transition;
            }
            if (version != seenVersion)
            {
                seenVersion = version;
                yield return current;
            }
            if (current.IsTerminal)
                yield break;
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>What an operation's work receives: its caller's context and a way to report progress.</summary>
internal sealed class OperationRun(OperationEntry entry, OperationContext context, TimeProvider time)
{
    internal OperationContext Context { get; } = context;

    internal string OperationId => entry.Status.OperationId;

    internal TimeProvider Time { get; } = time;

    internal void Report(long completed, long? total, string? stage) => entry.Report(new OperationProgress(completed, total, stage));
}
