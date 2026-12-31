using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>Implements search, explain, count, query validation, search sessions and point-in-time scans.</summary>
public sealed class LeanCorpusSearchGrpcService(ISearchService search, IScanService scans) : V1.SearchService.SearchServiceBase
{
    private const long MaximumMilliseconds = long.MaxValue / TimeSpan.TicksPerMillisecond;

    /// <inheritdoc />
    public override async Task<V1.SearchResponse> Search(V1.SearchRequest request, ServerCallContext context)
    {
        ServiceResult<SearchResponse> result = await search.SearchAsync(request.IndexName, GrpcContractMapper.ToContract(request), context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.ExplainResponse> Explain(V1.ExplainRequest request, ServerCallContext context)
    {
        ExplainRequest contract = new(request.DocumentId, GrpcContractMapper.ToContract(request.Query));
        ServiceResult<ExplainResponse> result = await search.ExplainAsync(request.IndexName, contract, context.CancellationToken).ConfigureAwait(false);
        return new V1.ExplainResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Explanation = GrpcContractMapper.ToGrpc(GrpcContractMapper.Unwrap(result)) };
    }

    /// <inheritdoc />
    public override async Task<V1.SuggestResponse> Suggest(V1.SuggestRequest request, ServerCallContext context)
    {
        SuggestRequest contract = new(
            request.Text,
            request.Field,
            request.Mode switch
            {
                V1.SuggestMode.Term => SuggestMode.Term,
                V1.SuggestMode.Completion => SuggestMode.Completion,
                _ => throw GrpcContractMapper.InvalidArgument($"'{request.Mode}' is not a suggest mode."),
            },
            request.Size == 0 ? 5 : request.Size,
            request.MaxEdits == 0 ? 2 : request.MaxEdits);
        ServiceResult<SuggestResponse> result = await search.SuggestAsync(request.IndexName, contract, context.CancellationToken).ConfigureAwait(false);
        V1.SuggestResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata) };
        foreach (SuggestEntry entry in GrpcContractMapper.Unwrap(result).Entries)
        {
            V1.SuggestEntry mapped = new() { Token = entry.Token };
            foreach (SuggestOption option in entry.Options)
            {
                V1.SuggestOption item = new() { Text = option.Text, DocumentFrequency = option.DocumentFrequency, Score = option.Score };
                if (option.EditDistance is { } distance)
                    item.EditDistance = distance;
                mapped.Options.Add(item);
            }
            response.Entries.Add(mapped);
        }
        return response;
    }

    /// <inheritdoc />
    public override async Task<V1.RankEvaluationResponse> EvaluateRanking(V1.RankEvaluationRequest request, ServerCallContext context)
    {
        RankEvaluationRequest contract = new(
            request.Requests.Select(rated => new RatedQuery(rated.Id, GrpcContractMapper.ToContract(rated.Query), rated.Ratings.Select(rating => new RatedDocument(rating.DocumentId, rating.Rating)).ToArray())).ToArray(),
            Enum.IsDefined((RankMetric)(int)request.Metric) ? (RankMetric)(int)request.Metric : throw GrpcContractMapper.InvalidArgument($"'{request.Metric}' is not a ranking metric."),
            request.K == 0 ? 10 : request.K,
            request.RelevantRatingThreshold == 0 ? 1 : request.RelevantRatingThreshold);
        ServiceResult<RankEvaluationResponse> result = await search.EvaluateRankingAsync(request.IndexName, contract, context.CancellationToken).ConfigureAwait(false);
        RankEvaluationResponse value = GrpcContractMapper.Unwrap(result);
        V1.RankEvaluationResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Metric = (V1.RankMetric)(int)value.Metric, Score = value.Score };
        foreach (RankEvaluationQueryResult detail in value.Details)
        {
            V1.RankEvaluationQueryResult mapped = new() { Id = detail.Id, Score = detail.Score, Failure = GrpcContractMapper.ToGrpc(detail.Failure) };
            mapped.UnratedDocuments.AddRange(detail.UnratedDocuments);
            response.Details.Add(mapped);
        }
        return response;
    }

    /// <inheritdoc />
    public override async Task<V1.CountResponse> Count(V1.CountRequest request, ServerCallContext context)
    {
        CountRequest contract = new(GrpcContractMapper.ToContract(request.Query), string.IsNullOrEmpty(request.SessionId) ? null : request.SessionId);
        ServiceResult<CountResponse> result = await search.CountAsync(request.IndexName, contract, context.CancellationToken).ConfigureAwait(false);
        CountResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.CountResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Count = value.Count, CommitGeneration = value.CommitGeneration };
    }

    /// <inheritdoc />
    public override async Task<V1.ValidateQueryResponse> ValidateQuery(V1.ValidateQueryRequest request, ServerCallContext context)
    {
        ServiceResult<ValidateQueryResponse> result = await search.ValidateQueryAsync(request.IndexName, new ValidateQueryRequest(GrpcContractMapper.ToContract(request.Query)), context.CancellationToken).ConfigureAwait(false);
        ValidateQueryResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.ValidateQueryResponse
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            Valid = value.Valid,
            Description = value.Description ?? string.Empty,
            Failure = GrpcContractMapper.ToGrpc(value.Failure),
        };
    }

    /// <inheritdoc />
    public override async Task<V1.SearchSessionResponse> OpenSession(V1.OpenSearchSessionRequest request, ServerCallContext context)
    {
        OpenSearchSessionRequest contract = new(request.HasKeepAliveMilliseconds ? KeepAlive(request.KeepAliveMilliseconds) : null);
        ServiceResult<SearchSessionResponse> result = await search.OpenSearchSessionAsync(request.IndexName, contract, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    private static TimeSpan KeepAlive(long milliseconds) =>
        Math.Clamp(milliseconds, 0, MaximumMilliseconds) == milliseconds
            ? TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond)
            : throw GrpcContractMapper.InvalidArgument("keep_alive_milliseconds is negative or too large.");

    public override async Task<V1.SearchSessionResponse> CloseSession(V1.CloseSearchSessionRequest request, ServerCallContext context)
    {
        ServiceResult<SearchSessionResponse> result = await search.CloseSearchSessionAsync(request.IndexName, request.SessionId, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task Scan(V1.ScanRequest request, IServerStreamWriter<V1.ScanBatch> responseStream, ServerCallContext context)
    {
        ServiceResult<IScanCursor> opened = await scans.OpenScanAsync(request.IndexName, GrpcContractMapper.ToContract(request), context.CancellationToken).ConfigureAwait(false);
        await using IScanCursor cursor = GrpcContractMapper.Unwrap(opened);
        // A client that stops reading must not pin the snapshot: writes are bounded by the same deadline as reads.
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        TimeSpan remaining = cursor.ExpiresUtc - DateTimeOffset.UtcNow;
        lifetime.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        try
        {
            while (await cursor.ReadNextAsync(lifetime.Token).ConfigureAwait(false) is { } batch)
            {
                V1.ScanBatch message = new()
                {
                    CursorJson = GrpcContractMapper.WriteCursor(batch.Cursor),
                    TotalHits = cursor.TotalHits,
                    CommitGeneration = cursor.CommitGeneration,
                };
                message.Hits.AddRange(batch.Hits.Select(GrpcContractMapper.ToGrpc));
                await responseStream.WriteAsync(message, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (ScanExpiredException exception)
        {
            throw GrpcContractMapper.ToRpcException(new ApiFailure(ApiFailureCodes.ScanExpired, exception.Message, Retryable: true), opened.Metadata.RequestId);
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            throw GrpcContractMapper.ToRpcException(new ApiFailure(ApiFailureCodes.ScanExpired, "The scan exceeded the maximum scan duration. Resume with the last cursor.", Retryable: true), opened.Metadata.RequestId);
        }
    }
}
