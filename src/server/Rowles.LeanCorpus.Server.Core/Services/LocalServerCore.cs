using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Diagnostics;
using Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Operations;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Services;

/// <summary>Implements the transport-neutral Community Server operations.</summary>
public sealed partial class LocalServerCore : IIndexService, IHealthService, IDocumentService, ISearchService, IScanService, IInspectionService, IIndexMaintenanceService, IOperationService, IDiagnosticsService, IDisposable
{
    private const string StorageError = ApiFailureCodes.StorageError;
    private const string IndexNotFound = ApiFailureCodes.IndexNotFound;
    private const string IndexNotFoundMessage = "The index does not exist.";

    private static readonly ActivitySource ActivitySource = new(ServerTelemetryIdentity.ActivitySourceName, ServerTelemetryIdentity.Version);
    private static readonly Meter ServerMeter = ServerMetrics.Meter;
    private static readonly Counter<long> RequestCounter = ServerMeter.CreateCounter<long>("leancorpus.server.requests", "{request}", "Requests admitted by operation.");
    private static readonly Histogram<double> RequestDuration = ServerMeter.CreateHistogram<double>("leancorpus.server.request.duration", "ms", "Elapsed time by operation.");
    private static readonly Counter<long> BulkOperationCounter = ServerMeter.CreateCounter<long>("leancorpus.server.bulk.operations", "{operation}", "Bulk document operations submitted.");
    private static readonly Counter<long> BulkFailureCounter = ServerMeter.CreateCounter<long>("leancorpus.server.bulk.failures", "{operation}", "Failed bulk document operations.");
    private static readonly Histogram<double> SearchDuration = ServerMeter.CreateHistogram<double>("leancorpus.server.search.duration", "ms", "Elapsed time per search across all indexes.");
    private readonly LocalIndexRegistry _registry;
    private readonly ServerCoreOptions _options;
    private readonly ServerPortSet _ports;
    private readonly ILocalIndexExecutor _executor;
    private readonly ConcurrentDictionary<string, IdempotencyStore> _idempotency = new(StringComparer.Ordinal);
    private readonly Lock _operationLock = new();
    private readonly Lock _shutdownLock = new();
    private readonly ManualResetEventSlim _operationsDrained = new(initialState: true);
    private readonly LocalSearchSessionRegistry _sessions;
    private readonly OperationRegistry _operations;
    private readonly SearchDiagnostics _diagnostics;
    private readonly ServerTelemetry _telemetry;
    private readonly ConcurrentDictionary<string, Activity> _requestActivities = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<LocalIndexExecutor.LocalScanCursor, byte> _scans = new();
    private int _openScans;
    private int _activeOperations;
    private int _draining;
    private int _disposed;

    private LocalServerCore(LocalIndexRegistry registry, ServerCoreOptions options, ServerPortSet ports, ILocalIndexExecutor executor, OperationRegistry operations, ServerTelemetry telemetry)
    {
        _registry = registry;
        _telemetry = telemetry;
        _operations = operations;
        _operations.Faulted = ReportFault;
        _options = options;
        _ports = ports;
        _executor = executor;
        _sessions = new LocalSearchSessionRegistry(options.MaximumSearchSessions, TimeProvider.System);
        _diagnostics = new SearchDiagnostics(options.SlowQueryThreshold, options.MaximumSlowQueries, TimeProvider.System);
    }

    /// <summary>Opens the local registry at the configured data root.</summary>
    /// <param name="options">The server options.</param>
    /// <param name="ports">The policy ports; the Community defaults when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels opening.</param>
    public static ValueTask<LocalServerCore> OpenAsync(
        ServerCoreOptions options,
        ServerPortSet? ports = null,
        CancellationToken cancellationToken = default)
        => OpenAsync(options, ports, indexes: null, cancellationToken);

    /// <summary>Opens the local registry at the configured data root, opening every index through <paramref name="indexes"/>.</summary>
    /// <param name="options">The server options.</param>
    /// <param name="ports">The policy ports; the Community defaults when <see langword="null"/>.</param>
    /// <param name="indexes">
    /// Opens and closes the physical indexes. The server closes the indexes it opened when it is disposed; the caller
    /// keeps ownership of the factory. When <see langword="null"/>, the server owns a private factory.
    /// </param>
    /// <param name="cancellationToken">Cancels opening.</param>
    public static async ValueTask<LocalServerCore> OpenAsync(
        ServerCoreOptions options,
        ServerPortSet? ports,
        ILeanCorpusIndexFactory? indexes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        string dataRoot = Path.GetFullPath(options.DataRoot);
        Directory.CreateDirectory(dataRoot);
        // Telemetry opens first, so an index opened below is collected from its first reading when collection was on.
        ServerTelemetry telemetry = await ServerTelemetry.OpenAsync(dataRoot, options, TimeProvider.System, cancellationToken).ConfigureAwait(false);
        LocalIndexRegistry registry;
        try
        {
            registry = await LocalIndexRegistry
                .OpenAsync(dataRoot, options, cancellationToken, indexes: indexes, metrics: telemetry.Collector)
                .ConfigureAwait(false);
        }
        catch
        {
            telemetry.Dispose();
            throw;
        }
        OperationRegistry operations;
        try
        {
            operations = await OperationRegistry.OpenAsync(
                dataRoot,
                new OperationLimits(options.MaximumConcurrentOperations, options.MaximumQueuedOperations, options.MaximumQueuedOperationsPerIndex, options.MaximumRetainedOperations),
                TimeProvider.System,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            registry.Dispose();
            telemetry.Dispose();
            throw;
        }
        return new LocalServerCore(registry, options, ports ?? ServerPortSet.Community, new LocalIndexExecutor(options), operations, telemetry);
    }

    /// <summary>Disposes all local index resources.</summary>
    public void Dispose()
    {
        lock (_shutdownLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            lock (_operationLock)
                Volatile.Write(ref _draining, 1);
            if (!_operationsDrained.Wait(_options.ShutdownTimeout))
                // Retain physical ownership on timeout. Callers may retry disposal
                // after admitted operations finish; this is not a successful close.
                throw new TimeoutException("Server shutdown is still draining admitted requests. Physical ownership is retained; retry disposal after those requests finish.");
            // Background operations are not admitted requests: stop them before their indexes close. A timeout throws
            // and keeps every index open, so a retried disposal waits for the same work instead of racing it.
            _operations.Shutdown(_options.ShutdownTimeout);
            _operations.Dispose();
            // No request is left to close a scan its caller still holds, and an open one would keep its index open.
            foreach (LocalIndexExecutor.LocalScanCursor scan in _scans.Keys)
            {
                if (!scan.TryStop(_options.ShutdownTimeout))
                    throw new TimeoutException("Server shutdown is still waiting for a scan to finish reading a batch. Physical ownership is retained; retry disposal.");
            }
            _sessions.Dispose();
            _registry.Dispose();
            // Telemetry stops last, after every index has closed; disposing records nothing, so a restart restores the switch.
            _telemetry.Dispose();
            Volatile.Write(ref _disposed, 1);
        }
    }

    internal ServerTelemetry TelemetryForTesting => _telemetry;

    /// <summary>
    /// Raised with the cause of a storage failure or a failed operation, which callers are not told. Hosts log it.
    /// Handlers run on the failing request or operation, and what they throw is ignored.
    /// </summary>
    public event Action<ServerFault>? Faulted;

    private void ReportFault(ServerFault fault)
    {
        try
        {
            Faulted?.Invoke(fault);
        }
        catch (Exception)
        {
            // Reporting a failure must not replace the answer to it.
        }
    }

    /// <summary>
    /// Why the recorded telemetry switch was ignored when the server opened, or <see langword="null"/>. Collection then
    /// starts off, and the next switch rewrites the file. Hosts log it at start.
    /// </summary>
    public string? TelemetryStateWarning => _telemetry.StateWarning;

    internal LocalIndexHandle? GetHandleForTesting(string indexName) => TryGetEntry(indexName, out IndexRuntimeEntry? entry) ? entry!.Handle : null;

    private bool TryGetEntry(string indexName, out IndexRuntimeEntry? entry)
    {
        entry = null;
        return !string.IsNullOrWhiteSpace(indexName) && _registry.TryGet(indexName, out entry);
    }
}
