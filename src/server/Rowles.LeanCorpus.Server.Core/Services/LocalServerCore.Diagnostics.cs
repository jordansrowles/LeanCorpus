using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Search diagnostics

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SlowQueryLogResponse>> GetSlowQueriesAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadDiagnostics, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<SlowQueryLogResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<SlowQueryLogResponse>(start.Context, failure);
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, _diagnostics.SlowQueries());
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchAnalyticsResponse>> GetSearchAnalyticsAsync(string indexName, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadDiagnostics, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<SearchAnalyticsResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<SearchAnalyticsResponse>(start.Context, failure);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<SearchAnalyticsResponse>(start.Context, new ApiFailure(IndexNotFound, IndexNotFoundMessage));
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, _diagnostics.Analytics(entry!.Registration.Name));
    }

    #endregion

    #region Telemetry

    private const int MaximumTelemetryInstrumentPrefixChars = 256;

    /// <inheritdoc />
    public async ValueTask<ServiceResult<TelemetryStatusResponse>> GetTelemetryStatusAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadTelemetry, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<TelemetryStatusResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<TelemetryStatusResponse>(start.Context, failure);
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, _telemetry.Status());
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<TelemetryStatusResponse>> SetTelemetryAsync(SetTelemetryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        OperationKind operation = request.Enabled ? OperationKind.EnableTelemetry : OperationKind.DisableTelemetry;
        using OperationStart start = await BeginAsync(operation, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<TelemetryStatusResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<TelemetryStatusResponse>(start.Context, failure);
        if (!await _telemetry.SetAsync(request.Enabled, cancellationToken).ConfigureAwait(false))
        {
            ApiFailure refused = new(ApiFailureCodes.TelemetryNotAllowed, "The host does not allow telemetry collection.");
            await PublishAuditAsync(start.Context, false, refused.Code, cancellationToken).ConfigureAwait(false);
            return Failure<TelemetryStatusResponse>(start.Context, refused);
        }
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, _telemetry.Status());
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<TelemetrySeriesResponse>> GetTelemetrySeriesAsync(TelemetrySeriesRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.ReadTelemetry, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<TelemetrySeriesResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<TelemetrySeriesResponse>(start.Context, failure);
        if (request.Instrument is { Length: > MaximumTelemetryInstrumentPrefixChars })
            return Failure<TelemetrySeriesResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidTelemetryRequest, $"The instrument prefix is longer than {MaximumTelemetryInstrumentPrefixChars} characters."));
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, _telemetry.Series(request));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<TelemetryTracesResponse>> GetTelemetryTracesAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadDiagnostics, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<TelemetryTracesResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<TelemetryTracesResponse>(start.Context, failure);
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, _telemetry.Traces());
    }

    #endregion
}
