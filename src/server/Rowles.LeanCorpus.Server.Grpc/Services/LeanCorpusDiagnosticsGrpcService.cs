using System.Globalization;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>Reads the slow-query log and per-index search analytics.</summary>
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
}
