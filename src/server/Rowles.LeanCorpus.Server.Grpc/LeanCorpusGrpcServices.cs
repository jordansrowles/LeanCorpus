using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc;

/// <summary>Maps the version-one gRPC services.</summary>
public static class LeanCorpusGrpcEndpointRouteBuilderExtensions
{
    /// <summary>Registers every version-one gRPC service against the shared Core contracts.</summary>
    public static IEndpointRouteBuilder MapLeanCorpusServerGrpc(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGrpcService<LeanCorpusSearchGrpcService>();
        endpoints.MapGrpcService<LeanCorpusDocumentGrpcService>();
        endpoints.MapGrpcService<LeanCorpusIndexGrpcService>();
        endpoints.MapGrpcService<LeanCorpusInspectionGrpcService>();
        endpoints.MapGrpcService<LeanCorpusHealthGrpcService>();
        return endpoints;
    }
}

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

/// <summary>Implements bulk writes and streaming ingest.</summary>
public sealed class LeanCorpusDocumentGrpcService(IDocumentService documents) : V1.DocumentService.DocumentServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.BulkDocumentsResponse> BulkDocuments(V1.BulkDocumentsRequest request, ServerCallContext context)
    {
        BulkDocumentsRequest contract = GrpcContractMapper.ToContract(request.IndexName, request.Operations, request.Refresh, request.IdempotencyKey, request.Durability);
        ServiceResult<BulkDocumentsResponse> result = await documents.BulkAsync(contract, context.CancellationToken).ConfigureAwait(false);
        BulkDocumentsResponse value = GrpcContractMapper.Unwrap(result);
        V1.BulkDocumentsResponse response = new()
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            Acknowledged = value.Acknowledged,
            WriteToken = GrpcContractMapper.ToGrpc(value.WriteToken),
        };
        if (value.CommitGeneration is long generation)
            response.CommitGeneration = generation;
        response.Items.AddRange(value.Items.Select(GrpcContractMapper.ToGrpc));
        return response;
    }

    /// <summary>
    /// Applies batches in arrival order and acknowledges each after its requested durability. A rejected batch is
    /// reported in its acknowledgement and the stream continues; authentication and authorisation failures end it.
    /// Flow control is HTTP/2's: the server reads the next batch only after acknowledging the previous one.
    /// </summary>
    public override async Task Ingest(IAsyncStreamReader<V1.IngestBatch> requestStream, IServerStreamWriter<V1.IngestAck> responseStream, ServerCallContext context)
    {
        await foreach (V1.IngestBatch batch in requestStream.ReadAllAsync(context.CancellationToken).ConfigureAwait(false))
        {
            V1.IngestAck ack = new() { BatchId = batch.BatchId };
            BulkDocumentsRequest contract;
            try
            {
                contract = GrpcContractMapper.ToContract(batch.IndexName, batch.Operations, batch.Refresh, batch.IdempotencyKey, batch.Durability);
            }
            catch (RpcException exception)
            {
                ack.Failure = new V1.ContractFailure
                {
                    Code = exception.Trailers.GetValue(GrpcContractMapper.FailureCodeTrailer) ?? "invalid_request",
                    Message = exception.Status.Detail,
                };
                await responseStream.WriteAsync(ack, context.CancellationToken).ConfigureAwait(false);
                continue;
            }

            ServiceResult<BulkDocumentsResponse> result = await documents.BulkAsync(contract, context.CancellationToken).ConfigureAwait(false);
            ack.RequestId = result.Metadata.RequestId;
            if (result.Failure is { Code: "unauthenticated" or "forbidden" } denied)
                throw GrpcContractMapper.ToRpcException(denied, result.Metadata.RequestId);
            if (result.Failure is { } failure)
            {
                ack.Failure = GrpcContractMapper.ToGrpc(failure);
            }
            else
            {
                BulkDocumentsResponse value = result.Value!;
                ack.Acknowledged = value.Acknowledged;
                ack.WriteToken = GrpcContractMapper.ToGrpc(value.WriteToken);
                if (value.CommitGeneration is long generation)
                    ack.CommitGeneration = generation;
                ack.Items.AddRange(value.Items.Select(GrpcContractMapper.ToGrpc));
            }
            await responseStream.WriteAsync(ack, context.CancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Implements index lifecycle and maintenance.</summary>
public sealed class LeanCorpusIndexGrpcService(IIndexService indices, IIndexMaintenanceService maintenance) : V1.IndexService.IndexServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.ListIndexesResponse> ListIndexes(Empty request, ServerCallContext context)
    {
        ServiceResult<IReadOnlyList<IndexSummary>> result = await indices.ListAsync(context.CancellationToken).ConfigureAwait(false);
        V1.ListIndexesResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata) };
        response.Indices.AddRange(GrpcContractMapper.Unwrap(result).Select(GrpcContractMapper.ToGrpc));
        return response;
    }

    /// <inheritdoc />
    public override async Task<V1.IndexMutationResponse> CreateIndex(V1.CreateIndexRequest request, ServerCallContext context)
    {
        CreateIndexRequest contract = new(
            request.IndexName,
            GrpcContractMapper.ToContract(request.Schema),
            new IndexTopologySettings(request.ShardCount == 0 ? 1 : request.ShardCount, request.ReplicaCount),
            GrpcContractMapper.ToContract(request.Settings));
        ServiceResult<IndexSummary> result = await indices.CreateAsync(contract, context.CancellationToken).ConfigureAwait(false);
        return new V1.IndexMutationResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Index = GrpcContractMapper.ToGrpc(GrpcContractMapper.Unwrap(result)) };
    }

    /// <inheritdoc />
    public override async Task<V1.DeleteIndexResponse> DeleteIndex(V1.DeleteIndexRequest request, ServerCallContext context)
    {
        ServiceResult<bool> result = await indices.DeleteAsync(new DeleteIndexRequest(request.IndexName, request.ConfirmationToken), context.CancellationToken).ConfigureAwait(false);
        return new V1.DeleteIndexResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Deleted = GrpcContractMapper.Unwrap(result) };
    }

    /// <inheritdoc />
    public override async Task<V1.IndexMutationResponse> UpdateSettings(V1.UpdateSettingsRequest request, ServerCallContext context)
    {
        UpdateIndexSettingsRequest contract = new(request.IndexName, GrpcContractMapper.ToContract(request.Settings), request.ConfirmationToken);
        ServiceResult<IndexSummary> result = await indices.UpdateSettingsAsync(contract, context.CancellationToken).ConfigureAwait(false);
        return new V1.IndexMutationResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Index = GrpcContractMapper.ToGrpc(GrpcContractMapper.Unwrap(result)) };
    }

    /// <inheritdoc />
    public override async Task<V1.IndexSchemaResponse> GetSchema(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<IndexSchemaResponse> result = await indices.GetSchemaAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        IndexSchemaResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.IndexSchemaResponse
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            IndexName = value.IndexName,
            Schema = GrpcContractMapper.ToGrpc(value.Schema),
            SchemaHash = value.SchemaHash,
            Settings = GrpcContractMapper.ToGrpc(value.Settings),
        };
    }

    /// <inheritdoc />
    public override async Task<V1.IndexStatisticsResponse> GetStatistics(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<IndexStatisticsResponse> result = await indices.GetStatisticsAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        IndexStatisticsResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.IndexStatisticsResponse
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            IndexName = value.IndexName,
            SchemaHash = value.SchemaHash,
            DocumentCount = value.DocumentCount,
            DeletedDocumentCount = value.DeletedDocumentCount,
            StorageBytes = value.StorageBytes,
            SegmentCount = value.SegmentCount,
            CommitGeneration = value.CommitGeneration,
        };
    }

    /// <inheritdoc />
    public override async Task<V1.RefreshIndexResponse> RefreshIndex(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<RefreshIndexResponse> result = await indices.RefreshAsync(new RefreshIndexRequest(request.IndexName), context.CancellationToken).ConfigureAwait(false);
        RefreshIndexResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.RefreshIndexResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), IndexName = value.IndexName, CommitGeneration = value.CommitGeneration };
    }

    /// <inheritdoc />
    public override async Task<V1.MaintenanceResponse> CommitIndex(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<IndexMaintenanceResponse> result = await maintenance.CommitAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.MaintenanceResponse> ForceMerge(V1.ForceMergeRequest request, ServerCallContext context)
    {
        ServiceResult<IndexMaintenanceResponse> result = await maintenance.ForceMergeAsync(request.IndexName, request.MaxSegments == 0 ? 1 : request.MaxSegments, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }
}

/// <summary>Implements bounded inspection.</summary>
public sealed class LeanCorpusInspectionGrpcService(IInspectionService service) : V1.InspectionService.InspectionServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.InspectionResponse> Inspect(V1.InspectionRequest request, ServerCallContext context)
    {
        if (!System.Enum.TryParse(request.Resource, ignoreCase: true, out InspectionResource resource) || !System.Enum.IsDefined(resource))
            throw GrpcContractMapper.ToRpcException(new ApiFailure("invalid_inspection_resource", $"'{request.Resource}' is not an inspection resource."), null);
        InspectionRequest contract = new(resource, request.Limit == 0 ? 100 : request.Limit, request.Arguments);
        ServiceResult<InspectionResponse> result = await service.InspectAsync(request.IndexName, contract, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }
}

/// <summary>Implements health and readiness.</summary>
public sealed class LeanCorpusHealthGrpcService(IHealthService service) : V1.HealthService.HealthServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.HealthResponse> GetHealth(Empty request, ServerCallContext context)
    {
        ServiceResult<HealthResponse> result = await service.GetHealthAsync(context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.ReadinessResponse> GetReadiness(Empty request, ServerCallContext context)
    {
        ServiceResult<ReadinessResponse> result = await service.GetReadinessAsync(context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }
}
