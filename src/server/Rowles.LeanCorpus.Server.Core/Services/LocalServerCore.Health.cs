using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    private const string Unhealthy = "unhealthy";
    private const string Draining = "draining";
    private const string DrainingMessage = "server is draining.";

    #region Health

    /// <inheritdoc />
    public async ValueTask<ServiceResult<HealthResponse>> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadHealth, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<HealthResponse>(start.Context, authenticationFailure);
        DateTimeOffset observedUtc = DateTimeOffset.UtcNow;
        if (Volatile.Read(ref _disposed) != 0)
            return Success(start.Context, new HealthResponse(false, Unhealthy, observedUtc, [], "server stopped."));
        if (Volatile.Read(ref _draining) != 0)
            return Success(start.Context, new HealthResponse(false, Draining, observedUtc, [], DrainingMessage));

        // Callers that cannot read index metadata (for example anonymous probes under Server-owned security) get the
        // overall status only, without index names or per-index state.
        bool includeIndices = await CanReadIndexMetadataAsync(start.Context, cancellationToken).ConfigureAwait(false);
        if (!TryEnterOperation())
            return Success(start.Context, new HealthResponse(false, Draining, observedUtc, [], DrainingMessage));

        try
        {
            (IReadOnlyList<IndexHealthSummary> indices, bool hasUnusable, bool hasDegraded) = ReadIndexHealth();
            if (!includeIndices)
                indices = [];
            if (hasUnusable)
                return Success(start.Context, new HealthResponse(false, Unhealthy, observedUtc, indices, "One or more indexes are unusable."));
            if (hasDegraded)
                return Success(start.Context, new HealthResponse(false, "degraded", observedUtc, indices, "One or more indexes are degraded; previously committed reads remain available."));
            return Success(start.Context, new HealthResponse(true, "healthy", observedUtc, indices, null));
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
            return Success(start.Context, new ReadinessResponse(false, Unhealthy, DateTimeOffset.UtcNow, "server stopped."));
        if (Volatile.Read(ref _draining) != 0)
            return Success(start.Context, new ReadinessResponse(false, Draining, DateTimeOffset.UtcNow, DrainingMessage));

        if (!TryEnterOperation())
            return Success(start.Context, new ReadinessResponse(false, Draining, DateTimeOffset.UtcNow, DrainingMessage));

        try
        {
            (IReadOnlyList<IndexHealthSummary> _, bool hasUnusable, bool hasDegraded) = ReadIndexHealth();
            if (hasUnusable)
                return Success(start.Context, new ReadinessResponse(false, Unhealthy, DateTimeOffset.UtcNow, "One or more indexes are unusable."));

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

    #endregion
}
