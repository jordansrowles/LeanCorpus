using System.Diagnostics;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Schema;
using Rowles.LeanCorpus.Server.Core.Storage;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Index management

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
            return Failure<bool>(start.Context, ConfirmationRequired("delete-index", request.IndexName, "Deleting an index requires a valid confirmation token."));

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
            return Failure<SchemaCompatibilityResponse>(start.Context, ConfirmationRequired("update-schema", request.IndexName, "Changing an index schema requires a valid confirmation token."));
        if (!TryGetEntry(request.IndexName, out IndexRuntimeEntry? entry))
            return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        IndexRegistration current = entry!.Registration;
        if (CompareSchema(current, request.Schema, out SchemaCompatibilityResponse? comparison) is { } invalid)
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
            if (await _registry.UpdateSchemaAsync(request.IndexName, current.SchemaHash, request.Schema, comparison.ProposedSchemaHash, cancellationToken).ConfigureAwait(false) is null)
                return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, comparison with { Applied = true });
        }
        catch (LocalExecutionException exception)
        {
            await PublishAuditAsync(start.Context, false, exception.Failure.Code, cancellationToken).ConfigureAwait(false);
            return Failure<SchemaCompatibilityResponse>(start.Context, exception.Failure);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await PublishAuditAsync(start.Context, false, "storage_error", cancellationToken).ConfigureAwait(false);
            return Failure<SchemaCompatibilityResponse>(start.Context, new ApiFailure("storage_error", "The local index storage operation failed."));
        }
    }

    /// <summary>
    /// Refuses an unconfirmed change and returns the token that confirms it, so a caller confirms in two steps: send the
    /// request, then send it again with the token. The token guards against accidents, not against callers; only callers
    /// already authorised for the change reach this point.
    /// </summary>
    private static ApiFailure ConfirmationRequired(string operation, string indexName, string message) =>
        new("confirmation_required", message + " Send the request again with the confirmationToken from these details.",
            Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["confirmationToken"] = ConfirmationTokens.Create(operation, indexName) });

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
            return Failure<IndexSummary>(start.Context, ConfirmationRequired("update-settings", request.IndexName, "Changing index settings requires a valid confirmation token."));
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
        // segment files that await deletion, which made a completed merge look partial.
        int after = afterLease.Searcher.GetSegmentReaders().Count;
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new IndexMaintenanceResponse(
            indexName, operationName, afterLease.CommitGeneration, before, after, merged, stopwatch.Elapsed.TotalMilliseconds));
    }

    private static IndexSummary ToSummary(IndexRuntimeEntry entry)
    {
        using SearcherLease lease = entry.Runtime.Searchers.AcquireLease();
        return new IndexSummary(entry.Registration.Name, entry.Registration.Id, entry.Registration.SchemaHash, lease.Searcher.Stats.LiveDocCount, entry.Registration.CreatedUtc);
    }

    #endregion
}
