using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Index;

/// <summary>
/// Owns one physical index directory: its writer (when writable), its searchers and their shutdown. All access is
/// lease-based, so closing never releases storage while an admitted operation or a searcher lease is still in use.
/// </summary>
/// <remarks>
/// <para>
/// Use <see cref="EnterOperation()"/> for writes, commits and refreshes, and <see cref="AcquireSearcher"/> for reads.
/// <see cref="CloseAsync"/> stops admitting new work, waits for admitted operations and searcher leases to finish, then
/// releases the writer and directory. Only after a successful close can the same directory be opened again.
/// </para>
/// <para>A failed close is not hidden: it is rethrown to every caller and reported by <see cref="GetDiagnostics"/>.</para>
/// </remarks>
public sealed class LeanCorpusIndexHandle : IDisposable, IAsyncDisposable
{
    private readonly PhysicalIndexRuntime _runtime;

    private LeanCorpusIndexHandle(PhysicalIndexRuntime runtime, LeanCorpusIndexOpenMode mode)
    {
        _runtime = runtime;
        Mode = mode;
    }

    /// <summary>Gets the full path of the index directory.</summary>
    public string Path => _runtime.Path;

    /// <summary>Gets whether this handle owns a writer.</summary>
    public LeanCorpusIndexOpenMode Mode { get; }

    /// <summary>Gets the identifier of this handle's physical runtime. Opening the directory again gives a new identifier.</summary>
    public Guid RuntimeId => _runtime.Id;

    internal PhysicalIndexRuntime Runtime => _runtime;

    /// <summary>Opens or creates the index at <paramref name="path"/>.</summary>
    /// <param name="path">The index directory.</param>
    /// <param name="options">Open options; <see langword="null"/> opens an existing index for reading and writing.</param>
    /// <returns>A handle that owns the index until it is closed.</returns>
    /// <exception cref="ArgumentException">The path is empty, an option is not defined, or a read-only open asks to create an index.</exception>
    /// <exception cref="DirectoryNotFoundException">The index or its directory must exist and the directory does not.</exception>
    /// <exception cref="InvalidDataException">The index must exist and the directory contains no committed index.</exception>
    /// <exception cref="IOException">A new index was requested and the directory already contains one, or the directory cannot be opened.</exception>
    public static LeanCorpusIndexHandle Open(string path, LeanCorpusIndexOpenOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        options ??= new LeanCorpusIndexOpenOptions();
        if (!Enum.IsDefined(options.Mode))
            throw new ArgumentException("The open mode is not defined.", nameof(options));
        if (!Enum.IsDefined(options.Creation))
            throw new ArgumentException("The creation mode is not defined.", nameof(options));
        if (options.Mode == LeanCorpusIndexOpenMode.ReadOnly && options.Creation == LeanCorpusIndexCreation.CreateNew)
            throw new ArgumentException("A read-only open cannot create an index.", nameof(options));

        string fullPath = System.IO.Path.GetFullPath(path);
        bool directoryExists = IndexDirectoryProbe.Exists(fullPath);
        bool committed = directoryExists && IndexDirectoryProbe.HasCommit(fullPath);
        bool create = !committed && options.Creation is LeanCorpusIndexCreation.CreateNew or LeanCorpusIndexCreation.OpenOrCreate;
        switch (options.Creation)
        {
            case LeanCorpusIndexCreation.OpenExisting or LeanCorpusIndexCreation.OpenDirectory when !directoryExists:
                throw new DirectoryNotFoundException($"No LeanCorpus index exists at '{fullPath}'.");
            case LeanCorpusIndexCreation.OpenExisting when !committed:
                throw new InvalidDataException($"The directory '{fullPath}' contains no committed LeanCorpus index.");
            case LeanCorpusIndexCreation.CreateNew when committed:
                throw new IOException($"The directory '{fullPath}' already contains a committed LeanCorpus index.");
        }
        if (create && options.Mode == LeanCorpusIndexOpenMode.ReadOnly)
            throw new InvalidDataException($"The directory '{fullPath}' contains no committed LeanCorpus index, and a read-only open cannot create one.");

        if (create && !directoryExists)
            IndexDirectoryProbe.Create(fullPath);
        PhysicalIndexRuntime? runtime = null;
        try
        {
            IndexWriterConfig? writerConfig = options.Mode == LeanCorpusIndexOpenMode.ReadWrite
                ? options.WriterConfig ?? new IndexWriterConfig()
                : null;
            runtime = new PhysicalIndexRuntime(fullPath, writerConfig, options.SearcherConfig);
            if (create)
                runtime.Commit(refresh: true);
            return new LeanCorpusIndexHandle(runtime, options.Mode);
        }
        catch (Exception openFailure)
        {
            List<Exception> failures = [openFailure];
            if (runtime is not null)
            {
                try { runtime.Dispose(); }
                catch (Exception closeFailure) { failures.Add(closeFailure); }
            }
            if (create && !directoryExists && failures.Count == 1)
            {
                // Only a directory this call created is removed, and only once the runtime has released it.
                try { IndexDirectoryProbe.Delete(fullPath); }
                catch (Exception cleanupFailure) when (cleanupFailure is IOException or UnauthorizedAccessException) { failures.Add(cleanupFailure); }
            }
            if (failures.Count > 1)
                throw new AggregateException("Opening the LeanCorpus index failed and its cleanup did not complete.", failures);
            throw;
        }
    }

    /// <summary>Gets whether <paramref name="path"/> contains a committed LeanCorpus index.</summary>
    /// <param name="path">The directory to check.</param>
    public static bool Exists(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = System.IO.Path.GetFullPath(path);
        return IndexDirectoryProbe.Exists(fullPath) && IndexDirectoryProbe.HasCommit(fullPath);
    }

    /// <summary>Admits an operation that may write, commit, refresh and search until it is disposed.</summary>
    /// <returns>The admitted operation. Dispose it promptly: close waits for every admitted operation.</returns>
    /// <exception cref="ObjectDisposedException">The handle is closing or closed.</exception>
    /// <exception cref="InvalidOperationException">The writer has failed. Reopen the index.</exception>
    public LeanCorpusIndexOperation EnterOperation() => EnterOperation(allowFaultedWriter: false);

    /// <summary>Admits an operation that may write, commit, refresh and search until it is disposed.</summary>
    /// <param name="allowFaultedWriter">
    /// Admits the operation even when the writer has failed, for example to read committed state or record diagnostics.
    /// Writes through a failed writer still throw.
    /// </param>
    /// <returns>The admitted operation. Dispose it promptly: close waits for every admitted operation.</returns>
    /// <exception cref="ObjectDisposedException">The handle is closing or closed.</exception>
    public LeanCorpusIndexOperation EnterOperation(bool allowFaultedWriter) =>
        new(_runtime, _runtime.EnterOperation(allowFaultedWriter));

    /// <summary>Acquires a searcher over the latest refreshed commit. Dispose the lease to release it.</summary>
    /// <exception cref="ObjectDisposedException">The handle is closing or closed.</exception>
    public SearcherLease AcquireSearcher() => _runtime.AcquireLease();

    /// <summary>Commits pending writes in a single admitted operation.</summary>
    /// <param name="refresh">Whether to refresh searchers after the commit.</param>
    /// <exception cref="InvalidOperationException">The handle is read-only or the writer has failed.</exception>
    public void Commit(bool refresh = false)
    {
        ThrowIfReadOnly();
        _runtime.Commit(refresh);
    }

    /// <summary>Refreshes searchers to the latest commit in a single admitted operation.</summary>
    /// <returns><see langword="true"/> when a newer commit became visible.</returns>
    public bool Refresh() => _runtime.Refresh();

    /// <summary>
    /// Opens an inspector over the latest commit, read through this handle's own searcher instead of a second directory.
    /// Searchers are refreshed first. The inspector holds an admitted operation and a searcher lease, so the handle
    /// cannot finish closing until it is disposed.
    /// </summary>
    /// <returns>An inspector bound to this handle. Dispose it promptly.</returns>
    /// <exception cref="ObjectDisposedException">The handle is closing or closed.</exception>
    /// <exception cref="IOException">Commits kept landing while the inspector opened; retry.</exception>
    public Inspection.IndexInspector OpenInspector()
    {
        const int attempts = 5;
        LeanCorpusIndexOperation operation = EnterOperation(allowFaultedWriter: true);
        try
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                operation.Refresh();
                Format.IndexFormatInventory format = Format.IndexFormatInspector.Inspect(_runtime.Directory);
                SearcherLease lease = operation.AcquireSearcher();
                try
                {
                    if (format.CommitGeneration == lease.CommitGeneration)
                        return new Inspection.IndexInspector(_runtime.Directory, format, lease.Searcher.GetSegmentReaders(), new InspectorBinding(lease, operation));
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
                // A commit landed between reading the inventory and taking the lease.
                lease.Dispose();
            }
            throw new IOException("The index committed repeatedly while the inspector was opening. Retry.");
        }
        catch
        {
            operation.Dispose();
            throw;
        }
    }

    /// <summary>Gets a point-in-time view of the handle's lifecycle and health.</summary>
    public LeanCorpusIndexDiagnostics GetDiagnostics()
    {
        PhysicalIndexRuntimeDiagnostics physical = _runtime.GetDiagnostics();
        return new LeanCorpusIndexDiagnostics(
            physical.RuntimeId,
            physical.State switch
            {
                PhysicalIndexRuntimeState.Opening => LeanCorpusIndexState.Opening,
                PhysicalIndexRuntimeState.Open => LeanCorpusIndexState.Open,
                PhysicalIndexRuntimeState.Quiescing => LeanCorpusIndexState.Quiescing,
                PhysicalIndexRuntimeState.Closing => LeanCorpusIndexState.Closing,
                PhysicalIndexRuntimeState.Closed => LeanCorpusIndexState.Closed,
                _ => LeanCorpusIndexState.Faulted,
            },
            physical.Health switch
            {
                PhysicalIndexRuntimeHealth.Healthy => LeanCorpusIndexHealth.Healthy,
                PhysicalIndexRuntimeHealth.Degraded => LeanCorpusIndexHealth.Degraded,
                _ => LeanCorpusIndexHealth.Faulted,
            },
            physical.WritesAllowed,
            physical.SearchesAllowed,
            physical.ReopenRequired,
            physical.ActiveOperations,
            physical.ActiveSearcherLeases,
            physical.CurrentGeneration,
            _runtime.ConsecutiveRefreshFailures,
            _runtime.ConsecutiveRefreshFailures > 0 ? _runtime.LastRefreshError : null,
            physical.LastFailure is { } failure ? new LeanCorpusIndexFailure(failure.Component, failure.Exception, failure.OccurredAt) : null,
            physical.LastCloseFailure);
    }

    internal PhysicalIndexRuntimeDiagnostics GetPhysicalDiagnostics() => _runtime.GetDiagnostics();

    /// <summary>
    /// Stops admitting work, waits for admitted operations and searcher leases, then releases the writer and directory.
    /// Every caller observes the same outcome; cancelling stops only this caller's wait, not the close.
    /// </summary>
    /// <param name="cancellationToken">Cancels this caller's wait.</param>
    public ValueTask CloseAsync(CancellationToken cancellationToken = default) => _runtime.CloseAsync(cancellationToken);

    /// <inheritdoc cref="CloseAsync"/>
    public ValueTask DisposeAsync() => _runtime.DisposeAsync();

    /// <summary>Closes the handle and blocks until the close completes. Prefer <see cref="CloseAsync"/>.</summary>
    public void Dispose() => _runtime.Dispose();

    private void ThrowIfReadOnly()
    {
        if (Mode == LeanCorpusIndexOpenMode.ReadOnly)
            throw new InvalidOperationException("The LeanCorpus index is open read-only.");
    }

    private sealed class InspectorBinding(SearcherLease lease, LeanCorpusIndexOperation operation) : IDisposable
    {
        public void Dispose()
        {
            try { lease.Dispose(); }
            finally { operation.Dispose(); }
        }
    }
}

/// <summary>
/// An admitted operation on a <see cref="LeanCorpusIndexHandle"/>. While it is held, the handle cannot finish closing,
/// so the writer and searchers it gives out stay valid. Dispose it promptly.
/// </summary>
public sealed class LeanCorpusIndexOperation : IDisposable
{
    private readonly PhysicalIndexRuntime _runtime;

    internal LeanCorpusIndexOperation(PhysicalIndexRuntime runtime, PhysicalIndexRuntime.OperationLease lease)
    {
        _runtime = runtime;
        Lease = lease;
    }

    internal PhysicalIndexRuntime.OperationLease Lease { get; }

    /// <summary>
    /// Gets the index writer. Use it only while this operation is held; the handle may release it once the operation
    /// is disposed.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The operation was disposed.</exception>
    /// <exception cref="InvalidOperationException">The handle is read-only.</exception>
    public IndexWriter Writer
    {
        get
        {
            Lease.EnsureOwner(_runtime);
            return _runtime.Writer;
        }
    }

    /// <summary>Commits pending writes.</summary>
    /// <param name="refresh">Whether to refresh searchers after the commit.</param>
    /// <exception cref="InvalidOperationException">The handle is read-only or the writer has failed.</exception>
    public void Commit(bool refresh = false) => _runtime.CommitUnderOperation(Lease, refresh);

    /// <summary>Refreshes searchers to the latest commit.</summary>
    /// <returns><see langword="true"/> when a newer commit became visible.</returns>
    public bool Refresh() => _runtime.RefreshUnderOperation(Lease);

    /// <summary>
    /// Acquires a searcher over the latest refreshed commit. This works while the handle is quiescing, so admitted
    /// work can finish its reads. Dispose the lease to release it.
    /// </summary>
    public SearcherLease AcquireSearcher()
    {
        PhysicalIndexRuntime.PhysicalSearcherLease lease = _runtime.AcquireSearcherUnderOperation(Lease);
        return new SearcherLease(lease.Searcher, lease.CommitGeneration, lease.ContentToken, lease.Dispose);
    }

    /// <summary>Ends the operation.</summary>
    public void Dispose() => Lease.Dispose();
}
