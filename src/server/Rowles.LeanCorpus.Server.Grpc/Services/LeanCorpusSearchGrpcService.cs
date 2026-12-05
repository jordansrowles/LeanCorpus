using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>Implements search, explain and point-in-time scans.</summary>
public sealed class LeanCorpusSearchGrpcService(ISearchService search, IScanService scans) : V1.SearchService.SearchServiceBase
{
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
            throw GrpcContractMapper.ToRpcException(new ApiFailure("scan_expired", exception.Message, Retryable: true), opened.Metadata.RequestId);
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            throw GrpcContractMapper.ToRpcException(new ApiFailure("scan_expired", "The scan exceeded the maximum scan duration. Resume with the last cursor.", Retryable: true), opened.Metadata.RequestId);
        }
    }
}
