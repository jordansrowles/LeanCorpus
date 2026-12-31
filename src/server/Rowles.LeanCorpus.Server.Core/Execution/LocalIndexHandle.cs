using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.DependencyInjection.Internal;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.Execution;

/// <summary>Supported local runtime boundary that never exposes engine lifecycle objects.</summary>
public sealed partial class LocalIndexHandle : IAsyncDisposable, IDisposable
{
    private readonly string _path;
    private readonly TimeSpan _commitInterval;
    private readonly TimeSpan _refreshInterval;
    private readonly ILocalCommitObserver _observer;
    private readonly ICommitInstallOperations _installOperations;
    private readonly SemaphoreSlim _transition = new(1, 1);
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ILeanCorpusIndexFactory _indexes;
    private readonly IAsyncDisposable? _ownedIndexes;
    private readonly LeanCorpusConfigurationProfile? _engineProfile;
    private readonly IMetricsCollector? _metrics;
    private IndexRuntime _runtime;
    private int _disposed;
    private int _installing;
    private int _activeSnapshots;
    private int _unusable;
    private readonly List<IDisposable> _heldSnapshots = [];
    private string? _lastInstallError;

    private LocalIndexHandle(
        LocalIndexDescriptor descriptor,
        string path,
        TimeSpan commitInterval,
        TimeSpan refreshInterval,
        LocalIndexOpenOwnership ownership,
        ILocalCommitObserver? observer,
        ICommitInstallOperations? installOperations)
    {
        Descriptor = descriptor;
        _path = path;
        _commitInterval = commitInterval;
        _refreshInterval = refreshInterval;
        _indexes = ownership.Indexes;
        _ownedIndexes = ownership.Owned;
        _engineProfile = ownership.EngineProfile;
        _metrics = ownership.Metrics;
        _observer = observer ?? NullLocalCommitObserver.Instance;
        _installOperations = installOperations ?? DefaultCommitInstallOperations.Instance;
        _runtime = null!;
    }

    /// <summary>
    /// Opens a handle for the physical index at <paramref name="path"/>. The index opens through <paramref name="indexes"/>;
    /// when it is <see langword="null"/>, the handle owns a private factory and closes it with the handle.
    /// </summary>
    internal static async ValueTask<LocalIndexHandle> OpenAsync(
        LocalIndexDescriptor descriptor,
        string path,
        TimeSpan commitInterval,
        TimeSpan refreshInterval,
        LocalIndexOpenMode mode,
        ILocalCommitObserver? observer = null,
        ICommitInstallOperations? installOperations = null,
        ILeanCorpusIndexFactory? indexes = null,
        LeanCorpusConfigurationProfile? engineProfile = null,
        CancellationToken cancellationToken = default,
        IMetricsCollector? metrics = null)
    {
        LeanCorpusIndexRegistry? owned = indexes is null ? new LeanCorpusIndexRegistry(new LeanCorpusIndexCollection()) : null;
        var handle = new LocalIndexHandle(descriptor, path, commitInterval, refreshInterval,
            new LocalIndexOpenOwnership(indexes ?? owned!, owned, engineProfile, metrics), observer, installOperations);
        try
        {
            handle._runtime = await handle.CreateRuntimeAsync(mode, cancellationToken).ConfigureAwait(false);
            return handle;
        }
        catch
        {
            if (owned is not null)
                await owned.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Gets the server-level descriptor.</summary>
    public LocalIndexDescriptor Descriptor { get; private set; }

    /// <summary>Gets the runtime for the internal Community composition boundary.</summary>
    internal IndexRuntime Runtime => _runtime;

    internal LocalIndexLifecycleDiagnostics GetLifecycleDiagnostics()
    {
        IndexRuntime runtime = _runtime;
        var physical = runtime.GetPhysicalDiagnostics();
        return new(Descriptor.Id.Value, physical.RuntimeId, runtime.Mode, runtime.CurrentServerSequence,
            Volatile.Read(ref _activeSnapshots), runtime.Commits.GetDiagnostics(), physical);
    }

    /// <summary>
    /// Registers a long-lived holder of a runtime pin, such as a search session. Every holder is disposed before the
    /// runtime is closed or replaced, so that a held snapshot never stalls a close, a schema change or a commit install.
    /// </summary>
    internal void AddHeldSnapshot(IDisposable holder)
    {
        lock (_heldSnapshots)
            _heldSnapshots.Add(holder);
    }

    /// <summary>Removes a holder that released its pin on its own.</summary>
    internal void RemoveHeldSnapshot(IDisposable holder)
    {
        lock (_heldSnapshots)
            _heldSnapshots.Remove(holder);
    }

    private void ReleaseHeldSnapshots()
    {
        IDisposable[] held;
        lock (_heldSnapshots)
        {
            held = [.. _heldSnapshots];
            _heldSnapshots.Clear();
        }
        foreach (IDisposable holder in held)
        {
            try { holder.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    internal LocalIndexHandleLifecycleState LifecycleState
    {
        get
        {
            if (_closed.Task.IsCompletedSuccessfully) return LocalIndexHandleLifecycleState.Closed;
            if (_closed.Task.IsFaulted || _closed.Task.IsCanceled) return LocalIndexHandleLifecycleState.Failed;
            return Volatile.Read(ref _disposed) == 0
                ? LocalIndexHandleLifecycleState.Active
                : LocalIndexHandleLifecycleState.Closing;
        }
    }

    /// <summary>Gets the current access mode.</summary>
    public LocalIndexOpenMode Mode => _runtime.Mode;

    /// <summary>Gets the explicit coordinator for this physical index.</summary>
    public ILocalCommitCoordinator CommitCoordinator => _runtime.Commits;

    /// <summary>Gets local health and commit state.</summary>
    public LocalIndexHealth Health
    {
        get
        {
            long visibleGeneration = 0;
            try
            {
                using SearcherLease visible = _runtime.Searchers.AcquireLease();
                visibleGeneration = visible.CommitGeneration;
            }
            catch (ObjectDisposedException)
            {
                // The unusable state below is the public indication that no
                // readable runtime remains available.
            }

            long durableGeneration = Math.Max(_runtime.Commits.LastReceipt?.CommitGeneration ?? 0, visibleGeneration);
            return new LocalIndexHealth(
                Mode,
                visibleGeneration,
                durableGeneration,
                _runtime.PendingOperations,
                _runtime.Commits.LastSuccessfulCommitUtc,
                _runtime.Commits.LastFailure?.Message,
                _runtime.Commits.ConsecutiveFailures,
                Volatile.Read(ref _activeSnapshots),
                Volatile.Read(ref _installing) != 0,
                IsUsable,
                _runtime.IsDegraded || !IsUsable || Volatile.Read(ref _lastInstallError) is not null,
                Volatile.Read(ref _lastInstallError));
        }
    }

    /// <summary>Gets whether this handle still has a readable local runtime.</summary>
    internal bool IsUsable => Volatile.Read(ref _unusable) == 0 && Volatile.Read(ref _disposed) == 0 && _runtime.SearchesAllowed;

    /// <inheritdoc />
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    internal async ValueTask<IDisposable> EnterOperationAsync(CancellationToken cancellationToken)
        => await EnterOperationWithLeaseAsync(cancellationToken).ConfigureAwait(false);

    internal async ValueTask<OperationLease> EnterOperationWithLeaseAsync(CancellationToken cancellationToken)
    {
        ThrowIfClosing();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosing();
            if (!IsUsable)
                throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.IndexUnusable, "The local index is unusable after a committed-state installation failure."));
            return new OperationLease(_operationGate, _runtime.EnterPhysicalOperation());
        }
        catch
        {
            _operationGate.Release();
            throw;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _ = CloseCoreAsync();
        return new ValueTask(_closed.Task);
    }

    private async Task CloseCoreAsync()
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ReleaseHeldSnapshots();
            await _runtime.DisposeAsync().ConfigureAwait(false);
            if (_ownedIndexes is not null)
                await _ownedIndexes.DisposeAsync().ConfigureAwait(false);
            _closed.TrySetResult();
        }
        catch (Exception failure) { _closed.TrySetException(failure); }
        finally
        {
            // Already queued callers must wake, observe closed admission and
            // unwind before these managed gates become collectable.
            _operationGate.Release();
        }
    }

    private void ThrowIfClosing() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    // The commit observer runs for every commit for the runtime's lifetime, so it must not take the open's token.
    private ValueTask<IndexRuntime> CreateRuntimeAsync(LocalIndexOpenMode mode, CancellationToken cancellationToken) =>
        IndexRuntime.OpenAsync(_indexes, _path, CompiledIndexSchema.Create(Descriptor.Schema, Descriptor.Topology ?? new(1, 0), Descriptor.Settings),
            _commitInterval, _refreshInterval, mode, _engineProfile, receipt => _observer.OnCommittedAsync(Descriptor, receipt, CancellationToken.None), cancellationToken, _metrics);

    private readonly record struct LocalIndexOpenOwnership(ILeanCorpusIndexFactory Indexes, IAsyncDisposable? Owned, LeanCorpusConfigurationProfile? EngineProfile, IMetricsCollector? Metrics);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An abandoned temporary directory is safe to inspect and recover at the next startup.
        }
    }

    internal sealed class OperationLease : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private readonly PhysicalIndexRuntime.OperationLease _physicalOperation;
        private int _released;
        internal PhysicalIndexRuntime.OperationLease PhysicalOperation => _physicalOperation;

        internal OperationLease(SemaphoreSlim gate, PhysicalIndexRuntime.OperationLease physicalOperation)
        {
            _gate = gate;
            _physicalOperation = physicalOperation;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                try { _physicalOperation.Dispose(); }
                finally { _gate.Release(); }
            }
        }
    }
}
