using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>
/// Reads in-memory search diagnostics and runtime telemetry. The search views hold query text, so they need
/// administrative access; telemetry readings hold no query text and are open to operators.
/// </summary>
public interface IDiagnosticsService
{
    /// <summary>Returns the most recent searches that exceeded the slow-query threshold.</summary>
    ValueTask<ServiceResult<SlowQueryLogResponse>> GetSlowQueriesAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns search counts, latency and frequent zero-hit queries for an index.</summary>
    ValueTask<ServiceResult<SearchAnalyticsResponse>> GetSearchAnalyticsAsync(string indexName, CancellationToken cancellationToken = default);

    /// <summary>Returns whether telemetry collection is on and how much history it keeps.</summary>
    ValueTask<ServiceResult<TelemetryStatusResponse>> GetTelemetryStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Switches telemetry collection on or off without restarting the server or reopening indexes. The choice survives
    /// a restart. Switching off discards the collected history.
    /// </summary>
    ValueTask<ServiceResult<TelemetryStatusResponse>> SetTelemetryAsync(SetTelemetryRequest request, CancellationToken cancellationToken = default);

    /// <summary>Returns the collected readings; an empty result, not a failure, while collection is off.</summary>
    ValueTask<ServiceResult<TelemetrySeriesResponse>> GetTelemetrySeriesAsync(TelemetrySeriesRequest request, CancellationToken cancellationToken = default);

    /// <summary>Returns recent span summaries. They may name indexes, so they need administrative access.</summary>
    ValueTask<ServiceResult<TelemetryTracesResponse>> GetTelemetryTracesAsync(CancellationToken cancellationToken = default);
}
