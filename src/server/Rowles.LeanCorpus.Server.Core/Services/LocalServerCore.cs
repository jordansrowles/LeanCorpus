using Rowles.LeanCorpus.DependencyInjection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Operations;
using Rowles.LeanCorpus.Server.Core.QueryTranslation;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Serialisation;
using Rowles.LeanCorpus.Server.Core.Storage;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Diagnostics;
namespace Rowles.LeanCorpus.Server.Core.Services;

/// <summary>Implements the transport-neutral Community Server operations.</summary>
public sealed partial class LocalServerCore : IIndexService, IHealthService, IDocumentService, ISearchService, IScanService, IInspectionService, IIndexMaintenanceService, IOperationService, IDiagnosticsService, IDisposable
{
    private static readonly ActivitySource ActivitySource = new("Rowles.LeanCorpus.Server");
    private static readonly Meter ServerMeter = ServerMetrics.Meter;
    private static readonly Counter<long> RequestCounter = ServerMeter.CreateCounter<long>("leancorpus.server.requests");
    private static readonly Histogram<double> RequestDuration = ServerMeter.CreateHistogram<double>("leancorpus.server.request.duration", "ms");
    private static readonly Counter<long> BulkOperationCounter = ServerMeter.CreateCounter<long>("leancorpus.server.bulk.operations");
    private static readonly Counter<long> BulkFailureCounter = ServerMeter.CreateCounter<long>("leancorpus.server.bulk.failures");
    private static readonly Histogram<double> SearchDuration = ServerMeter.CreateHistogram<double>("leancorpus.server.search.duration", "ms");
    private readonly LocalIndexRegistry _registry;
    private readonly ServerCoreOptions _options;
    private readonly ServerPortSet _ports;
    private readonly ILocalIndexExecutor _executor;
    private readonly DateTimeOffset _startedUtc;
    private readonly ConcurrentDictionary<string, IdempotencyStore> _idempotency = new(StringComparer.Ordinal);
    private readonly object _operationLock = new();
    private readonly object _shutdownLock = new();
    private readonly ManualResetEventSlim _operationsDrained = new(initialState: true);
    private readonly LocalSearchSessionRegistry _sessions;
    private readonly OperationRegistry _operations;
    private readonly SearchDiagnostics _diagnostics;
    private int _openScans;
    private int _activeOperations;
    private int _draining;
    private int _disposed;

    private LocalServerCore(LocalIndexRegistry registry, ServerCoreOptions options, ServerPortSet ports, ILocalIndexExecutor executor, OperationRegistry operations)
    {
        _registry = registry;
        _operations = operations;
        _options = options;
        _ports = ports;
        _executor = executor;
        _startedUtc = DateTimeOffset.UtcNow;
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
        LocalIndexRegistry registry = await LocalIndexRegistry
            .OpenAsync(dataRoot, options, cancellationToken, indexes: indexes)
            .ConfigureAwait(false);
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
            throw;
        }
        return new LocalServerCore(registry, options, ports ?? ServerPortSet.Community, new LocalIndexExecutor(options), operations);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IReadOnlyList<IndexSummary>>> ListAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ListIndexes, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<IReadOnlyList<IndexSummary>>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<IReadOnlyList<IndexSummary>>(start.Context, failure);
        IReadOnlyList<IndexSummary> summaries = _registry.List().Select(ToSummary).ToArray();
        return Success(start.Context, summaries);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexSummary>> CreateAsync(CreateIndexRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.CreateIndex, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<IndexSummary>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<IndexSummary>(start.Context, failure);
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<IndexSummary>(start.Context, featureFailure);
        if (!IndexName.IsValid(request.IndexName))
            return Failure<IndexSummary>(start.Context, new ApiFailure("invalid_index_name", "Index names may contain only ASCII letters, digits, underscores, and hyphens."));

        try
        {
            IndexSchemaValidator.Validate(request.Schema, request.Topology, request.Settings);
            CommunityTopologyValidator.Validate(request.Topology);
        }
        catch (InvalidOperationException exception)
        {
            return Failure<IndexSummary>(start.Context, new ApiFailure("invalid_topology", exception.Message));
        }
        catch (ArgumentException exception)
        {
            return Failure<IndexSummary>(start.Context, new ApiFailure("invalid_schema", exception.Message));
        }

        IndexRegistration registration = new(
            request.IndexName,
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            request.Schema,
            request.Topology,
            request.Settings,
            SchemaHash.Compute(request.Schema, request.Topology));

        await _ports.Lifecycle.OnTransitionAsync(
            new IndexLifecycleEvent(start.Context, request.IndexName, IndexLifecycleStage.Creating), cancellationToken).ConfigureAwait(false);
        try
        {
            IndexRuntimeEntry? entry = await _registry.CreateAsync(registration, cancellationToken).ConfigureAwait(false);
            if (entry is null)
            {
                await PublishAuditAsync(start.Context, false, "index_exists", cancellationToken).ConfigureAwait(false);
                return Failure<IndexSummary>(start.Context, new ApiFailure("index_exists", "An index or alias with that name already exists."));
            }

            await _ports.Lifecycle.OnTransitionAsync(
                new IndexLifecycleEvent(start.Context, request.IndexName, IndexLifecycleStage.Created), cancellationToken).ConfigureAwait(false);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, ToSummary(entry));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await PublishAuditAsync(start.Context, false, "storage_error", cancellationToken).ConfigureAwait(false);
            return Failure<IndexSummary>(start.Context, new ApiFailure("storage_error", "The local index storage operation failed."));
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<bool>> DeleteAsync(DeleteIndexRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.DeleteIndex, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<bool>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<bool>(start.Context, failure);
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<bool>(start.Context, featureFailure);
        if (!IndexName.IsValid(request.IndexName))
            return Failure<bool>(start.Context, new ApiFailure("invalid_index_name", "The index name is invalid."));
        if (AliasRefusal(request.IndexName) is { } aliasRefusal)
            return Failure<bool>(start.Context, aliasRefusal);
        if (!ConfirmationTokens.IsValid(request.ConfirmationToken, "delete-index", request.IndexName))
            return Failure<bool>(start.Context, new ApiFailure("confirmation_required", "Deleting an index requires a valid confirmation token."));

        await _ports.Lifecycle.OnTransitionAsync(
            new IndexLifecycleEvent(start.Context, request.IndexName, IndexLifecycleStage.Deleting), cancellationToken).ConfigureAwait(false);
        try
        {
            bool deleted = await _registry.DeleteAsync(request.IndexName, cancellationToken).ConfigureAwait(false);
            if (!deleted)
            {
                await PublishAuditAsync(start.Context, false, "index_not_found", cancellationToken).ConfigureAwait(false);
                return Failure<bool>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
            }

            _diagnostics.Forget(request.IndexName);
            await _ports.Lifecycle.OnTransitionAsync(
                new IndexLifecycleEvent(start.Context, request.IndexName, IndexLifecycleStage.Deleted), cancellationToken).ConfigureAwait(false);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, true);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await PublishAuditAsync(start.Context, false, "storage_error", cancellationToken).ConfigureAwait(false);
            return Failure<bool>(start.Context, new ApiFailure("storage_error", "The local index storage operation failed."));
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexSchemaResponse>> GetSchemaAsync(string indexName, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadIndexMetadata, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<IndexSchemaResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<IndexSchemaResponse>(start.Context, failure);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<IndexSchemaResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        return Success(start.Context, new IndexSchemaResponse(
            entry!.Registration.Name,
            entry.Registration.Schema,
            entry.Registration.SchemaHash,
            entry.Registration.Settings,
            FieldCapabilityRules.For(entry.Registration.Schema)));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<ServerCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadCapabilities, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<ServerCapabilities>(start.Context, authenticationFailure);
        return Success(start.Context, ServerCapabilitiesBuilder.Build(_options));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SchemaCompatibilityResponse>> CheckSchemaAsync(UpdateIndexSchemaRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.ReadIndexMetadata, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<SchemaCompatibilityResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<SchemaCompatibilityResponse>(start.Context, failure);
        if (!TryGetEntry(request.IndexName, out IndexRuntimeEntry? entry))
            return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (CompareSchema(entry!.Registration, request.Schema, out SchemaCompatibilityResponse? comparison) is { } invalid)
            return Failure<SchemaCompatibilityResponse>(start.Context, invalid);
        return Success(start.Context, comparison!);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SchemaCompatibilityResponse>> UpdateSchemaAsync(UpdateIndexSchemaRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.UpdateIndexSchema, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<SchemaCompatibilityResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<SchemaCompatibilityResponse>(start.Context, failure);
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<SchemaCompatibilityResponse>(start.Context, featureFailure);
        if (!IndexName.IsValid(request.IndexName))
            return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("invalid_index_name", "The index name is invalid."));
        if (AliasRefusal(request.IndexName) is { } aliasRefusal)
            return Failure<SchemaCompatibilityResponse>(start.Context, aliasRefusal);
        if (!ConfirmationTokens.IsValid(request.ConfirmationToken ?? string.Empty, "update-schema", request.IndexName))
            return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("confirmation_required", "Changing an index schema requires a valid confirmation token."));
        if (!TryGetEntry(request.IndexName, out IndexRuntimeEntry? entry))
            return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (CompareSchema(entry!.Registration, request.Schema, out SchemaCompatibilityResponse? comparison) is { } invalid)
            return Failure<SchemaCompatibilityResponse>(start.Context, invalid);
        if (!comparison!.Compatible)
        {
            string blocking = string.Join(" ", comparison.Changes.Where(change => change.RequiresReindex).Select(change => change.Description));
            await PublishAuditAsync(start.Context, false, "schema_incompatible", cancellationToken).ConfigureAwait(false);
            return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("schema_incompatible", $"The schema change requires a reindex: {blocking}"));
        }
        if (comparison.Changes.Count == 0)
            return Success(start.Context, comparison);

        try
        {
            if (await _registry.UpdateSchemaAsync(request.IndexName, request.Schema, comparison.ProposedSchemaHash, cancellationToken).ConfigureAwait(false) is null)
                return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, comparison with { Applied = true });
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await PublishAuditAsync(start.Context, false, "storage_error", cancellationToken).ConfigureAwait(false);
            return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("storage_error", "The local index storage operation failed."));
        }
    }

    private static ApiFailure? CompareSchema(IndexRegistration registration, IndexSchema? proposed, out SchemaCompatibilityResponse? comparison)
    {
        comparison = null;
        if (proposed is null)
            return new ApiFailure("invalid_schema", "A proposed schema is required.");
        try
        {
            IndexSchemaValidator.Validate(proposed, registration.Topology, registration.Settings);
        }
        catch (ArgumentException exception)
        {
            return new ApiFailure("invalid_schema", exception.Message);
        }
        IReadOnlyList<SchemaChange> changes = SchemaCompatibility.Compare(registration.Schema, proposed);
        comparison = new SchemaCompatibilityResponse(
            registration.Name,
            SchemaCompatibility.IsCompatible(changes),
            changes,
            registration.SchemaHash,
            SchemaHash.Compute(proposed, registration.Topology));
        return null;
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexStatisticsResponse>> GetStatisticsAsync(string indexName, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadIndexMetadata, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<IndexStatisticsResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<IndexStatisticsResponse>(start.Context, failure);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<IndexStatisticsResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));

        using SearcherLease lease = entry!.Runtime.Searchers.AcquireLease();
        var stats = lease.Searcher.Stats;
        var size = lease.Searcher.GetIndexSize();
        IndexStatisticsResponse response = new(
            indexName,
            entry.Registration.SchemaHash,
            stats.LiveDocCount,
            Math.Max(0, stats.TotalDocCount - stats.LiveDocCount),
            size.TotalSizeBytes,
            lease.Searcher.GetSegmentReaders().Count,
            lease.CommitGeneration);
        return Success(start.Context, response);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexSummary>> UpdateSettingsAsync(UpdateIndexSettingsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.UpdateIndexSettings, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<IndexSummary>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<IndexSummary>(start.Context, failure);
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<IndexSummary>(start.Context, featureFailure);
        if (!IndexName.IsValid(request.IndexName))
            return Failure<IndexSummary>(start.Context, new ApiFailure("invalid_index_name", "The index name is invalid."));
        if (AliasRefusal(request.IndexName) is { } aliasRefusal)
            return Failure<IndexSummary>(start.Context, aliasRefusal);
        if (!ConfirmationTokens.IsValid(request.ConfirmationToken ?? string.Empty, "update-settings", request.IndexName))
            return Failure<IndexSummary>(start.Context, new ApiFailure("confirmation_required", "Changing index settings requires a valid confirmation token."));
        if (!TryGetEntry(request.IndexName, out IndexRuntimeEntry? existing))
            return Failure<IndexSummary>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));

        try
        {
            IndexSchemaValidator.Validate(existing!.Registration.Schema, existing.Registration.Topology, request.Settings);
            IndexRuntimeEntry? entry = await _registry.UpdateSettingsAsync(request.IndexName, request.Settings, cancellationToken).ConfigureAwait(false);
            if (entry is null)
                return Failure<IndexSummary>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, ToSummary(entry));
        }
        catch (ArgumentException exception)
        {
            return Failure<IndexSummary>(start.Context, new ApiFailure("invalid_settings", exception.Message));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await PublishAuditAsync(start.Context, false, "storage_error", cancellationToken).ConfigureAwait(false);
            return Failure<IndexSummary>(start.Context, new ApiFailure("storage_error", "The local index storage operation failed."));
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<RefreshIndexResponse>> RefreshAsync(RefreshIndexRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.RefreshIndex, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<RefreshIndexResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<RefreshIndexResponse>(start.Context, failure);
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<RefreshIndexResponse>(start.Context, featureFailure);
        if (!TryGetEntry(request.IndexName, out IndexRuntimeEntry? entry))
            return Failure<RefreshIndexResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));

        try
        {
            entry!.Runtime.CommitOrThrow(refresh: true);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await PublishAuditAsync(start.Context, false, "storage_error", cancellationToken).ConfigureAwait(false);
            return Failure<RefreshIndexResponse>(start.Context, new ApiFailure("storage_error", "The local index storage operation failed."));
        }
        using SearcherLease lease = entry.Runtime.Searchers.AcquireLease();
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new RefreshIndexResponse(request.IndexName, lease.CommitGeneration));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<IndexMaintenanceResponse>> CommitAsync(string indexName, CancellationToken cancellationToken = default) =>
        RunMaintenanceAsync(OperationKind.CommitIndex, indexName, "commit", static runtime =>
        {
            runtime.CommitOrThrow(refresh: true);
            return 0;
        }, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ServiceResult<IndexMaintenanceResponse>> ForceMergeAsync(string indexName, int maxSegments, CancellationToken cancellationToken = default) =>
        maxSegments < 1
            ? ValueTask.FromResult(ServiceResult<IndexMaintenanceResponse>.Failed(
                new ResponseMetadata(Guid.NewGuid().ToString("N"), ServerApiVersions.V1, DateTimeOffset.UtcNow),
                new ApiFailure("invalid_operation", "maxSegments must be at least 1.")))
            : RunMaintenanceAsync(OperationKind.ForceMergeIndex, indexName, "forcemerge", runtime => runtime.ForceMerge(maxSegments), cancellationToken);

    private async ValueTask<ServiceResult<IndexMaintenanceResponse>> RunMaintenanceAsync(
        OperationKind kind,
        string indexName,
        string operationName,
        Func<IndexRuntime, int> action,
        CancellationToken cancellationToken)
    {
        using OperationStart start = await BeginAsync(kind, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<IndexMaintenanceResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<IndexMaintenanceResponse>(start.Context, failure);
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<IndexMaintenanceResponse>(start.Context, featureFailure);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<IndexMaintenanceResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));

        Stopwatch stopwatch = Stopwatch.StartNew();
        int before;
        using (SearcherLease beforeLease = entry!.Runtime.Searchers.AcquireLease())
            before = beforeLease.Searcher.GetSegmentReaders().Count;
        int merged;
        try
        {
            merged = action(entry.Runtime);
        }
        catch (InvalidOperationException exception)
        {
            await PublishAuditAsync(start.Context, false, "invalid_operation", cancellationToken).ConfigureAwait(false);
            return Failure<IndexMaintenanceResponse>(start.Context, new ApiFailure("invalid_operation", exception.Message));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await PublishAuditAsync(start.Context, false, "storage_error", cancellationToken).ConfigureAwait(false);
            return Failure<IndexMaintenanceResponse>(start.Context, new ApiFailure("storage_error", "The local index storage operation failed."));
        }
        using SearcherLease afterLease = entry.Runtime.Searchers.AcquireLease();
        // Count the segments the published reader serves. The on-disk size report also counts superseded
        // segment files that await deletion, which made a completed merge look partial (F12).
        int after = afterLease.Searcher.GetSegmentReaders().Count;
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new IndexMaintenanceResponse(
            indexName, operationName, afterLease.CommitGeneration, before, after, merged, stopwatch.Elapsed.TotalMilliseconds));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<BulkDocumentsResponse>> BulkAsync(BulkDocumentsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.WriteDocuments, request.IndexName, null, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<BulkDocumentsResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<BulkDocumentsResponse>(start.Context, failure);

        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, true), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure("route_unavailable", "The write cannot execute on this server."));
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<BulkDocumentsResponse>(start.Context, featureFailure);
        if (!TryGetEntry(request.IndexName, out IndexRuntimeEntry? entry))
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (request.Operations is null || request.Operations.Count < 1 || request.Operations.Count > _options.MaximumBulkOperations)
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure("invalid_bulk_request", "The request contains an invalid number of document operations."));
        if (!Enum.IsDefined(request.Durability))
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure("invalid_durability", "The requested write durability is not recognised."));
        if (request.Durability is RequestedWriteDurability.Quorum or RequestedWriteDurability.Replicated)
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure("durability_not_supported", "Community Server supports Memory and LocalFsync write durability only."));

        IdempotencyStore.Reservation? reservation = null;
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            IdempotencyStore idempotency = _idempotency.GetOrAdd(entry!.Registration.Id, _ => new IdempotencyStore(_options.MaximumIdempotencyEntries));
            string fingerprint = Fingerprint(request);
            string scopedKey = start.Context.Caller.SubjectId + ":" + request.IdempotencyKey;
            while (reservation is null)
            {
                // The key is claimed before the write runs: one request executes, identical ones replay its outcome
                // and a different request with the same key is refused before it changes anything.
                IdempotencyStore.Lookup lookup = idempotency.Claim(scopedKey, fingerprint);
                if (lookup.Conflict)
                    return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure("idempotency_conflict", "The idempotency key was already used for a different request."));
                if (lookup.Pending is { } pending)
                {
                    if (await pending.WaitAsync(cancellationToken).ConfigureAwait(false) is { } replay)
                        return Success(start.Context, replay);
                    // The request that held the key failed without a response, so the key is free to claim again.
                    continue;
                }
                reservation = lookup.Reservation;
            }
        }

        using IdempotencyStore.Reservation? claimed = reservation;
        BulkOperationCounter.Add(request.Operations.Count);
        LocalWriteResult local = await _executor.WriteAsync(start.Context, entry!.Handle, request, cancellationToken).ConfigureAwait(false);
        foreach (BulkDocumentResult item in local.Items)
            if (!item.Accepted)
                BulkFailureCounter.Add(1);
        WriteAcknowledgement acknowledgement = await _ports.WriteAcknowledgements.AcknowledgeAsync(
            new WriteCommitState(start.Context, request.IndexName, local.SequenceNumber, local.Committed, request.Refresh && local.Committed && local.AcceptedOperations > 0), cancellationToken).ConfigureAwait(false);
        WriteToken? token = local.AcceptedOperations == 0
            ? null
            : new WriteToken(1, entry.Registration.Id, local.SequenceNumber, local.Receipt?.CommitGeneration, local.Receipt?.ContentToken);
        BulkDocumentsResponse response = new(local.Items, acknowledgement.IsAcknowledged, local.Receipt?.CommitGeneration ?? local.VisibleGeneration, token);
        claimed?.Complete(response);
        await PublishAuditAsync(start.Context, acknowledgement.IsAcknowledged, acknowledgement.IsAcknowledged ? null : "write_not_acknowledged", cancellationToken).ConfigureAwait(false);
        return Success(start.Context, response);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchResponse>> SearchAsync(string indexName, SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<SearchResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<SearchResponse>(start.Context, failure);
        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, false), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return Failure<SearchResponse>(start.Context, new ApiFailure("route_unavailable", "The search cannot execute on this server."));
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<SearchResponse>(start.Context, featureFailure);
        ConsistencyDecision consistency = await _ports.Consistency.ResolveAsync(start.Context, request.Consistency, cancellationToken).ConfigureAwait(false);
        if (!consistency.IsAllowed)
            return Failure<SearchResponse>(start.Context, new ApiFailure("consistency_unavailable", consistency.Reason ?? "The requested consistency is unavailable."));
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<SearchResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        LocalSearchSession? session = null;
        if (request.SessionId is not null)
        {
            if (_executor is not LocalIndexExecutor)
                return Failure<SearchResponse>(start.Context, new ApiFailure("unsupported_search", "Search sessions need the local index executor."));
            if (request.Consistency == RequestedConsistency.ReadYourWrites)
                return Failure<SearchResponse>(start.Context, new ApiFailure("invalid_search_request", "A search session reads a fixed snapshot and cannot wait for a write."));
            session = _sessions.Find(indexName, request.SessionId);
            if (session is null)
                return Failure<SearchResponse>(start.Context, LocalIndexExecutor.SessionNotFound());
        }
        if (request.Consistency == RequestedConsistency.ReadYourWrites)
        {
            if (request.ReadToken is not { } token)
                return Failure<SearchResponse>(start.Context, new ApiFailure("write_token_required", "ReadYourWrites consistency requires a write token."));
            if (token.Version != 1 || token.SequenceNumber <= 0 || !string.Equals(token.IndexId, entry!.Registration.Id, StringComparison.Ordinal))
                return Failure<SearchResponse>(start.Context, new ApiFailure("invalid_write_token", "The write token does not belong to this index."));
            try
            {
                using CancellationTokenSource consistencyWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                consistencyWait.CancelAfter(_options.MaximumConsistencyWait);
                await entry.Runtime.Commits.WaitUntilCommittedAsync(token.SequenceNumber, consistencyWait.Token).ConfigureAwait(false);
                entry.Runtime.Refresh();
            }
            catch (OperationCanceledException)
            {
                return Failure<SearchResponse>(start.Context, new ApiFailure(cancellationToken.IsCancellationRequested ? "consistency_wait_cancelled" : "consistency_wait_timeout", "Waiting for the requested write did not complete within the configured limit.", true));
            }
        }
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            SearchResponse response = session is null
                ? await _executor.SearchAsync(start.Context, entry!.Handle, request, cancellationToken).ConfigureAwait(false)
                : await ((LocalIndexExecutor)_executor).SearchAsync(start.Context, entry!.Handle, request, session, () => _sessions.Now, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            RequestDuration.Record(stopwatch.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("operation", nameof(OperationKind.Search)));
            SearchDuration.Record(stopwatch.Elapsed.TotalMilliseconds);
            _diagnostics.RecordSearch(entry!.Registration.Name, start.Context.Caller.SubjectId, request.Query, stopwatch.Elapsed, response.TotalHits, null);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, response);
        }
        catch (LocalExecutionException exception)
        {
            return SearchFailed(start.Context, entry!, request, stopwatch, exception.Failure);
        }
        catch (Rowles.LeanCorpus.Search.QueryExpansionLimitException exception)
        {
            return SearchFailed(start.Context, entry!, request, stopwatch, new ApiFailure("query_too_complex", exception.Message));
        }
        catch (NotSupportedException exception)
        {
            return SearchFailed(start.Context, entry!, request, stopwatch, new ApiFailure("unsupported_search", exception.Message));
        }
        catch (ArgumentException exception)
        {
            return SearchFailed(start.Context, entry!, request, stopwatch, new ApiFailure("invalid_sort", exception.Message));
        }
    }

    private ServiceResult<SearchResponse> SearchFailed(OperationContext context, IndexRuntimeEntry entry, SearchRequest request, Stopwatch stopwatch, ApiFailure failure)
    {
        _diagnostics.RecordSearch(entry.Registration.Name, context.Caller.SubjectId, request.Query, stopwatch.Elapsed, null, failure.Code);
        return Failure<SearchResponse>(context, failure);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IScanCursor>> OpenScanAsync(string indexName, ScanRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Scan, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<IScanCursor>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<IScanCursor>(start.Context, failure);
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<IScanCursor>(start.Context, featureFailure);
        if (_executor is not LocalIndexExecutor local)
            return Failure<IScanCursor>(start.Context, new ApiFailure("scan_not_supported", "Scans need the local index executor."));
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<IScanCursor>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (Interlocked.Increment(ref _openScans) > _options.MaximumConcurrentScans)
        {
            Interlocked.Decrement(ref _openScans);
            return Failure<IScanCursor>(start.Context, new ApiFailure("scan_limit_reached", "Too many scans are open. Retry after one completes.", true));
        }

        bool opened = false;
        try
        {
            IScanCursor cursor = await local.OpenScanAsync(entry!.Handle, request, () => Interlocked.Decrement(ref _openScans), cancellationToken).ConfigureAwait(false);
            opened = true;
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, cursor);
        }
        catch (LocalExecutionException exception)
        {
            return Failure<IScanCursor>(start.Context, exception.Failure);
        }
        catch (Rowles.LeanCorpus.Search.QueryExpansionLimitException exception)
        {
            return Failure<IScanCursor>(start.Context, new ApiFailure("query_too_complex", exception.Message));
        }
        finally
        {
            if (!opened)
                Interlocked.Decrement(ref _openScans);
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<ExplainResponse>> ExplainAsync(string indexName, ExplainRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<ExplainResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<ExplainResponse>(start.Context, failure);
        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, false), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return Failure<ExplainResponse>(start.Context, new ApiFailure("route_unavailable", "The explanation cannot execute on this server."));
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<ExplainResponse>(start.Context, featureFailure);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<ExplainResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        try
        {
            ExplainResponse response = await _executor.ExplainAsync(start.Context, entry!.Handle, request, cancellationToken).ConfigureAwait(false);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, response);
        }
        catch (LocalExecutionException exception)
        {
            return Failure<ExplainResponse>(start.Context, exception.Failure);
        }
        catch (NotSupportedException exception)
        {
            return Failure<ExplainResponse>(start.Context, new ApiFailure("explain_not_supported", exception.Message));
        }
        catch (ArgumentException exception)
        {
            return Failure<ExplainResponse>(start.Context, new ApiFailure("invalid_explain_request", exception.Message));
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<CountResponse>> CountAsync(string indexName, CountRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<CountResponse>(start.Context, refused);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<CountResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        LocalSearchSession? session = null;
        if (request.SessionId is not null && (session = _sessions.Find(indexName, request.SessionId)) is null)
            return Failure<CountResponse>(start.Context, LocalIndexExecutor.SessionNotFound());
        try
        {
            CountResponse response = await ((LocalIndexExecutor)_executor).CountAsync(entry!.Handle, request, session, () => _sessions.Now, cancellationToken).ConfigureAwait(false);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, response);
        }
        catch (LocalExecutionException exception)
        {
            return Failure<CountResponse>(start.Context, exception.Failure);
        }
        catch (Rowles.LeanCorpus.Search.QueryExpansionLimitException exception)
        {
            return Failure<CountResponse>(start.Context, new ApiFailure("query_too_complex", exception.Message));
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<ValidateQueryResponse>> ValidateQueryAsync(string indexName, ValidateQueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<ValidateQueryResponse>(start.Context, refused);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<ValidateQueryResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        ValidateQueryResponse response = await ((LocalIndexExecutor)_executor).ValidateQueryAsync(entry!.Handle, request, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, response);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchSessionResponse>> OpenSearchSessionAsync(string indexName, OpenSearchSessionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<SearchSessionResponse>(start.Context, refused);
        TimeSpan keepAlive = request.KeepAlive ?? _options.DefaultSearchSessionKeepAlive;
        if (keepAlive <= TimeSpan.Zero || keepAlive > _options.MaximumSearchSessionKeepAlive)
            return Failure<SearchSessionResponse>(start.Context, new ApiFailure("invalid_search_request", $"The session keep-alive must be positive and at most {_options.MaximumSearchSessionKeepAlive}."));
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<SearchSessionResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (!_sessions.TryReserve())
            return Failure<SearchSessionResponse>(start.Context, new ApiFailure("search_session_limit_reached", "Too many search sessions are open. Close one or retry after one expires.", true));
        LocalSearchSession session;
        try
        {
            session = await ((LocalIndexExecutor)_executor).OpenSearchSessionAsync(entry!.Handle, indexName, keepAlive, _sessions.Now, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _sessions.CancelReservation();
            throw;
        }
        _sessions.Add(session);
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new SearchSessionResponse(session.Id, indexName, session.CommitGeneration, session.ExpiresUtc));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchSessionResponse>> CloseSearchSessionAsync(string indexName, string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<SearchSessionResponse>(start.Context, refused);
        if (!_sessions.Close(indexName, sessionId, out LocalSearchSession? closed))
            return Failure<SearchSessionResponse>(start.Context, LocalIndexExecutor.SessionNotFound());
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new SearchSessionResponse(closed!.Id, indexName, closed.CommitGeneration, _sessions.Now));
    }

    /// <summary>The admission checks shared by search operations that run only on the local executor.</summary>
    private async ValueTask<ApiFailure?> AdmitLocalSearchAsync(OperationStart start, CancellationToken cancellationToken)
    {
        if (start.Failure is { } authenticationFailure)
            return authenticationFailure;
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return failure;
        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, false), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return new ApiFailure("route_unavailable", "The operation cannot execute on this server.");
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return featureFailure;
        return _executor is LocalIndexExecutor ? null : new ApiFailure("unsupported_search", "This operation needs the local index executor.");
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<InspectionResponse>> InspectAsync(string indexName, InspectionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Inspect, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<InspectionResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<InspectionResponse>(start.Context, failure);
        InspectionDecision decision = await _ports.Inspection.EvaluateAsync(start.Context, request, cancellationToken).ConfigureAwait(false);
        if (!decision.IsAllowed)
            return Failure<InspectionResponse>(start.Context, new ApiFailure("inspection_denied", decision.Reason ?? "The inspection request is not allowed."));
        if (request.Limit < 1 || request.Limit > _options.MaximumInspectionItems || request.Limit > decision.MaximumLimit)
            return Failure<InspectionResponse>(start.Context, new ApiFailure("invalid_inspection_limit", "The inspection limit is outside the configured bounds."));

        IndexRuntimeEntry? entry = null;
        if (request.Resource is not InspectionResource.IndexInventory)
        {
            if (!TryGetEntry(indexName, out entry))
                return Failure<InspectionResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        }

        object payload;
        bool truncated = false;
        switch (request.Resource)
        {
            case InspectionResource.IndexInventory:
                IReadOnlyList<IndexRuntimeEntry> inventory = _registry.List();
                payload = inventory.Take(request.Limit).Select(ToSummary).ToArray();
                truncated = inventory.Count > request.Limit;
                break;
            case InspectionResource.Storage:
                using (SearcherLease storageLease = entry!.Runtime.Searchers.AcquireLease())
                {
                    var size = storageLease.Searcher.GetIndexSize();
                    payload = new StorageInspectionPayload(indexName, size.TotalSizeBytes, size.SegmentCount, size.Segments);
                }
                break;
            case InspectionResource.ReaderState:
                ReaderManagerDiagnostics diagnostics = entry!.Runtime.Searchers.GetReaderDiagnostics();
                payload = new ReaderInspectionPayload(
                    indexName,
                    diagnostics.ActiveReaders,
                    diagnostics.ActiveLeases,
                    diagnostics.Refreshes,
                    diagnostics.RefreshFailures,
                    diagnostics.DisposedReaders,
                    entry.Runtime.Searchers.ConsecutiveRefreshFailures,
                    entry.Runtime.Searchers.LastRefreshError?.Message);
                break;
            case InspectionResource.Fields:
                payload = entry!.Registration.Schema.Fields.ToArray();
                break;
            case InspectionResource.Segments:
                using (SearcherLease segmentLease = entry!.Runtime.Searchers.AcquireLease())
                    payload = segmentLease.Searcher.GetIndexSize().Segments.Take(request.Limit).ToArray();
                break;
            case InspectionResource.Documents:
                using (SearcherLease documentLease = entry!.Runtime.Searchers.AcquireLease())
                {
                    TopDocs docs = documentLease.Searcher.Search(new MatchAllDocsQuery(), request.Limit);
                    payload = docs.ScoreDocs.Select(score => ToBoundedInspectionDocument(documentLease, score, _options.MaximumInspectionValueLength)).ToArray();
                    truncated = docs.TotalHits > request.Limit;
                }
                break;
            case InspectionResource.Terms:
            case InspectionResource.Postings:
            case InspectionResource.VectorGraph:
                return Failure<InspectionResponse>(start.Context, new ApiFailure("inspection_not_supported", $"Inspection resource '{request.Resource}' has a typed endpoint: inspection/terms, inspection/postings or inspection/field-statistics."));
            case InspectionResource.Analysis:
                return Failure<InspectionResponse>(start.Context, new ApiFailure("inspection_not_supported", "Analysis is available through the analyse endpoint."));
            case InspectionResource.EnterpriseTopology:
                return Failure<InspectionResponse>(start.Context, new ApiFailure("inspection_not_supported", $"Inspection resource '{request.Resource}' is not available in Community Server."));
            default:
                return Failure<InspectionResponse>(start.Context, new ApiFailure("invalid_inspection_resource", "The inspection resource is not recognised."));
        }

        JsonElement data = payload switch
        {
            IndexSummary[] inventory => JsonSerializer.SerializeToElement(inventory, ServerCoreJsonSerialiserContext.Default.IndexSummaryArray),
            StorageInspectionPayload storage => JsonSerializer.SerializeToElement(storage, ServerCoreJsonSerialiserContext.Default.StorageInspectionPayload),
            ReaderInspectionPayload reader => JsonSerializer.SerializeToElement(reader, ServerCoreJsonSerialiserContext.Default.ReaderInspectionPayload),
            IndexFieldDefinition[] fields => JsonSerializer.SerializeToElement(fields, ServerCoreJsonSerialiserContext.Default.IndexFieldDefinitionArray),
            SegmentSizeReport[] segments => JsonSerializer.SerializeToElement(segments, ServerCoreJsonSerialiserContext.Default.SegmentSizeReportArray),
            BoundedInspectionDocument[] documents => JsonSerializer.SerializeToElement(documents, ServerCoreJsonSerialiserContext.Default.BoundedInspectionDocumentArray),
            _ => throw new InvalidOperationException("The inspection payload type is not registered for serialisation.")
        };
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new InspectionResponse(request.Resource, data, truncated));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<HealthResponse>> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadHealth, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<HealthResponse>(start.Context, authenticationFailure);
        DateTimeOffset observedUtc = DateTimeOffset.UtcNow;
        if (Volatile.Read(ref _disposed) != 0)
            return Success(start.Context, new HealthResponse(false, "unhealthy", observedUtc, [], "server stopped."));
        if (Volatile.Read(ref _draining) != 0)
            return Success(start.Context, new HealthResponse(false, "draining", observedUtc, [], "server is draining."));

        // Callers that cannot read index metadata (for example anonymous probes under Server-owned security) get the
        // overall status only, without index names or per-index state.
        bool includeIndices = await CanReadIndexMetadataAsync(start.Context, cancellationToken).ConfigureAwait(false);
        if (!TryEnterOperation())
            return Success(start.Context, new HealthResponse(false, "draining", observedUtc, [], "server is draining."));

        try
        {
            (IReadOnlyList<IndexHealthSummary> indices, bool hasUnusable, bool hasDegraded) = ReadIndexHealth();
            if (!includeIndices)
                indices = [];
            string status = hasUnusable ? "unhealthy" : hasDegraded ? "degraded" : "healthy";
            string? reason = hasUnusable
                ? "One or more indexes are unusable."
                : hasDegraded
                    ? "One or more indexes are degraded; previously committed reads remain available."
                    : null;
            return Success(start.Context, new HealthResponse(status == "healthy", status, observedUtc, indices, reason));
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<ReadinessResponse>> GetReadinessAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadReadiness, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<ReadinessResponse>(start.Context, authenticationFailure);
        if (Volatile.Read(ref _disposed) != 0)
            return Success(start.Context, new ReadinessResponse(false, "unhealthy", DateTimeOffset.UtcNow, "server stopped."));
        if (Volatile.Read(ref _draining) != 0)
            return Success(start.Context, new ReadinessResponse(false, "draining", DateTimeOffset.UtcNow, "server is draining."));

        if (!TryEnterOperation())
            return Success(start.Context, new ReadinessResponse(false, "draining", DateTimeOffset.UtcNow, "server is draining."));

        try
        {
            (IReadOnlyList<IndexHealthSummary> _, bool hasUnusable, bool hasDegraded) = ReadIndexHealth();
            if (hasUnusable)
                return Success(start.Context, new ReadinessResponse(false, "unhealthy", DateTimeOffset.UtcNow, "One or more indexes are unusable."));

            // Degraded indexes remain ready because previously committed reads are
            // still available. An unusable index is the readiness boundary.
            return Success(start.Context, new ReadinessResponse(true, "ready", DateTimeOffset.UtcNow,
                hasDegraded ? "One or more indexes are degraded; writes may be unavailable." : null));
        }
        finally
        {
            ExitOperation();
        }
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
            _sessions.Dispose();
            _registry.Dispose();
            Volatile.Write(ref _disposed, 1);
        }
    }

    private async ValueTask<OperationStart> BeginAsync(OperationKind operation, string? indexName, string? correlationId, string? idempotencyKey, CancellationToken cancellationToken)
    {
        string requestId = Guid.NewGuid().ToString("N");
        RequestCounter.Add(1, new KeyValuePair<string, object?>("operation", operation.ToString()));
        bool observesLifecycleOnly = operation is OperationKind.ReadHealth or OperationKind.ReadReadiness;
        if (!observesLifecycleOnly && !TryEnterOperation())
        {
            OperationContext rejected = new(requestId, operation, CallerIdentity.Anonymous, DateTimeOffset.UtcNow, indexName, correlationId, idempotencyKey);
            return new OperationStart(this, rejected, new ApiFailure("server_stopping", "The server is stopping and is not accepting new operations."), entered: false);
        }

        AuthenticationResult authentication;
        try
        {
            authentication = await _ports.Authentication.AuthenticateAsync(new AuthenticationRequest(null, null), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (!observesLifecycleOnly)
                ExitOperation();
            throw;
        }
        CallerIdentity caller = authentication.Caller ?? CallerIdentity.Anonymous;
        OperationContext context = new(requestId, operation, caller, DateTimeOffset.UtcNow, indexName, correlationId, idempotencyKey);
        return authentication.FailureReason is { Length: > 0 } reason
            ? new OperationStart(this, context, new ApiFailure("unauthenticated", reason), !observesLifecycleOnly)
            : new OperationStart(this, context, null, !observesLifecycleOnly);
    }

    private bool TryEnterOperation()
    {
        lock (_operationLock)
        {
            if (_draining != 0)
                return false;
            if (_activeOperations++ == 0)
                _operationsDrained.Reset();
            return true;
        }
    }

    private void ExitOperation()
    {
        lock (_operationLock)
        {
            if (--_activeOperations == 0)
                _operationsDrained.Set();
        }
    }

    private async ValueTask<ApiFailure?> AuthoriseAsync(OperationContext context, EndpointAccess access, CancellationToken cancellationToken)
    {
        AuthorisationDecision decision = await _ports.Authorisation.AuthoriseAsync(new OperationPermission(context, access), cancellationToken).ConfigureAwait(false);
        if (decision.IsAllowed)
            return null;
        ApiFailure failure = context.Caller.IsAuthenticated
            ? new ApiFailure("forbidden", "The caller is not authorised to perform this operation.")
            : new ApiFailure("unauthenticated", "Authentication is required for this operation.");
        // Denials are always audited so that probing and privilege errors are visible to administrators.
        await PublishAuditAsync(context, false, failure.Code, cancellationToken).ConfigureAwait(false);
        return failure;
    }

    private async ValueTask<bool> CanReadIndexMetadataAsync(OperationContext context, CancellationToken cancellationToken)
    {
        OperationContext metadata = context with { Operation = OperationKind.ReadIndexMetadata };
        AuthorisationDecision decision = await _ports.Authorisation.AuthoriseAsync(new OperationPermission(metadata, EndpointAccess.Public), cancellationToken).ConfigureAwait(false);
        return decision.IsAllowed;
    }

    private async ValueTask<ApiFailure?> RequireLocalFeatureAsync(OperationContext context, CancellationToken cancellationToken)
    {
        EntitlementDecision entitlement = await _ports.Entitlements.EvaluateAsync(ServerFeature.LocalServer, cancellationToken).ConfigureAwait(false);
        return entitlement.IsAllowed ? null : new ApiFailure("feature_unavailable", entitlement.Reason ?? "The local server feature is unavailable.");
    }

    private async ValueTask PublishAuditAsync(OperationContext context, bool success, string? failureCode, CancellationToken cancellationToken) =>
        await _ports.Audit.PublishAsync(new AuditEvent(context, success, failureCode), cancellationToken).ConfigureAwait(false);

    internal OperationRegistry OperationsForTesting => _operations;

    internal LocalIndexRegistry RegistryForTesting => _registry;

    internal LocalIndexHandle? GetHandleForTesting(string indexName) => TryGetEntry(indexName, out IndexRuntimeEntry? entry) ? entry!.Handle : null;

    private bool TryGetEntry(string indexName, out IndexRuntimeEntry? entry)
    {
        entry = null;
        return !string.IsNullOrWhiteSpace(indexName) && _registry.TryGet(indexName, out entry);
    }

    private ResponseMetadata Metadata(OperationContext context) => new(context.RequestId, ServerApiVersions.V1, DateTimeOffset.UtcNow);

    private ServiceResult<T> Success<T>(OperationContext context, T value) => ServiceResult<T>.Success(Metadata(context), value);

    private ServiceResult<T> Failure<T>(OperationContext context, ApiFailure failure) => ServiceResult<T>.Failed(Metadata(context), failure);

    private static IndexSummary ToSummary(IndexRuntimeEntry entry)
    {
        using SearcherLease lease = entry.Runtime.Searchers.AcquireLease();
        return new IndexSummary(entry.Registration.Name, entry.Registration.Id, entry.Registration.SchemaHash, lease.Searcher.Stats.LiveDocCount, entry.Registration.CreatedUtc);
    }

    private (IReadOnlyList<IndexHealthSummary> Indices, bool HasUnusable, bool HasDegraded) ReadIndexHealth()
    {
        IndexRuntimeEntry[] entries = _registry.List().ToArray();
        IndexHealthSummary[] indices = new IndexHealthSummary[entries.Length];
        bool hasUnusable = false;
        bool hasDegraded = false;
        for (int i = 0; i < entries.Length; i++)
        {
            IndexRuntimeEntry entry = entries[i];
            LocalIndexHealth health = entry.Handle.Health;
            indices[i] = new IndexHealthSummary(
                entry.Registration.Name,
                entry.Registration.Id,
                health.Mode.ToString(),
                health.VisibleGeneration,
                health.DurableGeneration,
                health.PendingOperations,
                health.LastSuccessfulCommitUtc,
                health.LastCommitError,
                health.ConsecutiveCommitFailures,
                health.ActiveSnapshotLeases,
                health.IsInstalling,
                health.IsUsable,
                health.IsDegraded,
                health.LastInstallError);
            hasUnusable |= !health.IsUsable;
            hasDegraded |= health.IsDegraded;
        }
        return (indices, hasUnusable, hasDegraded);
    }

    private static BoundedInspectionDocument ToBoundedInspectionDocument(SearcherLease lease, ScoreDoc scoreDocument, int maximumValueLength)
    {
        IReadOnlyDictionary<string, IReadOnlyList<string>> stored = lease.Searcher.GetStoredFields(scoreDocument.DocId);
        string documentId = stored.TryGetValue(ServerDocumentMapper.DocumentIdField, out IReadOnlyList<string>? identifiers) && identifiers.Count > 0
            ? identifiers[0]
            : scoreDocument.DocId.ToString(CultureInfo.InvariantCulture);
        string raw = stored.TryGetValue(ServerDocumentMapper.RawDocumentField, out IReadOnlyList<string>? rawDocuments) && rawDocuments.Count > 0
            ? rawDocuments[0]
            : string.Empty;
        bool truncated = raw.Length > maximumValueLength;
        return new BoundedInspectionDocument(documentId, truncated ? raw[..maximumValueLength] : raw, truncated);
    }

    private static ExplainResponse ToExplainResponse(Explanation explanation) =>
        new(explanation.Score > 0f, explanation.Score, explanation.Description, explanation.Details.Select(ToExplainResponse).ToArray());

    private static string Fingerprint(BulkDocumentsRequest request)
    {
        string serialised = JsonSerializer.Serialize(request, ServerJsonSerialiserContext.Default.BulkDocumentsRequest);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialised)));
    }

    private sealed class OperationStart(LocalServerCore owner, OperationContext context, ApiFailure? failure, bool entered) : IDisposable
    {
        private int _disposed;

        internal OperationContext Context { get; } = context;

        internal ApiFailure? Failure { get; } = failure;

        public void Dispose()
        {
            if (entered && Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ExitOperation();
        }
    }
}
