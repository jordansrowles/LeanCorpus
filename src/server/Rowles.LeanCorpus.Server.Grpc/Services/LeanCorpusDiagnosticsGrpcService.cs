using System.Globalization;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>Reads the slow-query log, per-index search analytics and runtime telemetry, and switches telemetry on or off.</summary>
public sealed class LeanCorpusDiagnosticsGrpcService(IDiagnosticsService diagnostics) : V1.DiagnosticsService.DiagnosticsServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.SlowQueryLogResponse> GetSlowQueries(Empty request, ServerCallContext context)
    {
        ServiceResult<SlowQueryLogResponse> result = await diagnostics.GetSlowQueriesAsync(context.CancellationToken).ConfigureAwait(false);
        SlowQueryLogResponse value = GrpcContractMapper.Unwrap(result);
        V1.SlowQueryLogResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata) };
        if (value.ThresholdMilliseconds is { } threshold)
            response.ThresholdMilliseconds = threshold;
        foreach (SlowQueryEntry entry in value.Entries)
        {
            V1.SlowQueryEntry mapped = new()
            {
                ObservedUtc = entry.ObservedUtc.ToString("O", CultureInfo.InvariantCulture),
                IndexName = entry.IndexName,
                Actor = entry.Actor,
                DurationMilliseconds = entry.DurationMilliseconds,
                QueryJson = entry.Query is { } query ? ByteString.CopyFromUtf8(query.GetRawText()) : ByteString.Empty,
            };
            if (entry.TotalHits is { } hits)
                mapped.TotalHits = hits;
            if (entry.FailureCode is { } code)
                mapped.FailureCode = code;
            response.Entries.Add(mapped);
        }
        return response;
    }

    /// <inheritdoc />
    public override async Task<V1.SearchAnalyticsResponse> GetSearchAnalytics(V1.SearchAnalyticsRequest request, ServerCallContext context)
    {
        ServiceResult<SearchAnalyticsResponse> result = await diagnostics.GetSearchAnalyticsAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        SearchAnalyticsResponse value = GrpcContractMapper.Unwrap(result);
        V1.SearchAnalyticsResponse response = new()
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            IndexName = value.IndexName,
            SinceUtc = value.SinceUtc.ToString("O", CultureInfo.InvariantCulture),
            Searches = value.Searches,
            ZeroHitSearches = value.ZeroHitSearches,
            FailedSearches = value.FailedSearches,
            MeanDurationMilliseconds = value.MeanDurationMilliseconds,
            P50DurationMilliseconds = value.P50DurationMilliseconds,
            P95DurationMilliseconds = value.P95DurationMilliseconds,
            MaxDurationMilliseconds = value.MaxDurationMilliseconds,
        };
        response.TopZeroHitQueries.AddRange(value.TopZeroHitQueries.Select(query => new V1.QueryFrequency { QueryJson = ByteString.CopyFromUtf8(query.Query.GetRawText()), Count = query.Count }));
        return response;
    }

    #region Telemetry

    /// <inheritdoc />
    public override async Task<V1.TelemetryStatusResponse> GetTelemetryStatus(Empty request, ServerCallContext context)
        => ToGrpc(await diagnostics.GetTelemetryStatusAsync(context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task<V1.TelemetryStatusResponse> SetTelemetry(V1.SetTelemetryRequest request, ServerCallContext context)
        => ToGrpc(await diagnostics.SetTelemetryAsync(new SetTelemetryRequest(request.Enabled), context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task<V1.TelemetrySeriesResponse> GetTelemetrySeries(V1.TelemetrySeriesRequest request, ServerCallContext context)
    {
        DateTimeOffset? since = null;
        if (request.SinceUtc.Length > 0)
        {
            if (!DateTimeOffset.TryParse(request.SinceUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
                throw GrpcContractMapper.InvalidArgument("since_utc must be an ISO 8601 time.");
            since = parsed;
        }
        ServiceResult<TelemetrySeriesResponse> result = await diagnostics.GetTelemetrySeriesAsync(
            new TelemetrySeriesRequest(request.Instrument.Length > 0 ? request.Instrument : null, since), context.CancellationToken).ConfigureAwait(false);
        TelemetrySeriesResponse value = GrpcContractMapper.Unwrap(result);
        V1.TelemetrySeriesResponse response = new()
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            Enabled = value.Enabled,
            CollectingSinceUtc = Format(value.CollectingSinceUtc),
            IntervalMilliseconds = value.IntervalMilliseconds,
        };
        foreach (TelemetrySeries series in value.Series)
        {
            V1.TelemetrySeries mapped = new()
            {
                Meter = series.Meter,
                Instrument = series.Instrument,
                Unit = series.Unit ?? string.Empty,
                Kind = series.Kind switch
                {
                    TelemetryInstrumentKind.Histogram => V1.TelemetryInstrumentKind.Histogram,
                    TelemetryInstrumentKind.Gauge => V1.TelemetryInstrumentKind.Gauge,
                    _ => V1.TelemetryInstrumentKind.Counter,
                },
            };
            if (series.MeterVersion is not null)
                mapped.MeterVersion = series.MeterVersion;
            foreach ((string key, string tagValue) in series.Tags)
                mapped.Tags[key] = tagValue;
            foreach (TelemetryPoint point in series.Points)
            {
                V1.TelemetryPoint mappedPoint = new() { StartUtc = Format(point.StartUtc), Value = point.Value, Count = point.Count };
                if (point.Minimum is { } minimum)
                    mappedPoint.Minimum = minimum;
                if (point.Maximum is { } maximum)
                    mappedPoint.Maximum = maximum;
                if (point.P50 is { } p50)
                    mappedPoint.P50 = p50;
                if (point.P95 is { } p95)
                    mappedPoint.P95 = p95;
                if (point.P99 is { } p99)
                    mappedPoint.P99 = p99;
                mapped.Points.Add(mappedPoint);
            }
            response.Series.Add(mapped);
        }
        return response;
    }

    /// <inheritdoc />
    public override async Task<V1.TelemetryTracesResponse> GetTelemetryTraces(Empty request, ServerCallContext context)
    {
        ServiceResult<TelemetryTracesResponse> result = await diagnostics.GetTelemetryTracesAsync(context.CancellationToken).ConfigureAwait(false);
        TelemetryTracesResponse value = GrpcContractMapper.Unwrap(result);
        V1.TelemetryTracesResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Enabled = value.Enabled };
        foreach (TelemetrySpan span in value.Spans)
        {
            var mapped = new V1.TelemetrySpan
            {
                Source = span.Source,
                Name = span.Name,
                StartUtc = Format(span.StartUtc),
                DurationMilliseconds = span.DurationMilliseconds,
                Status = span.Status,
                IndexName = span.IndexName ?? string.Empty,
                ErrorType = span.ErrorType ?? string.Empty,
                TraceId = span.TraceId,
                SpanId = span.SpanId,
                ParentSpanId = span.ParentSpanId ?? string.Empty,
            };
            if (span.SourceVersion is not null)
                mapped.SourceVersion = span.SourceVersion;
            response.Spans.Add(mapped);
        }
        return response;
    }

    private static V1.TelemetryStatusResponse ToGrpc(ServiceResult<TelemetryStatusResponse> result)
    {
        TelemetryStatusResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.TelemetryStatusResponse
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            Enabled = value.Enabled,
            AllowedByHost = value.AllowedByHost,
            CollectingSinceUtc = Format(value.CollectingSinceUtc),
            IntervalMilliseconds = value.IntervalMilliseconds,
            RetentionMilliseconds = value.RetentionMilliseconds,
            Series = value.Series,
            MaximumSeries = value.MaximumSeries,
            DroppedReadings = value.DroppedReadings,
            Traces = value.Traces,
            MemoryBudgetBytes = value.MemoryBudgetBytes,
            StateWarning = value.StateWarning ?? string.Empty,
        };
    }

    private static string Format(DateTimeOffset? value) => value?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;

    #endregion
}
