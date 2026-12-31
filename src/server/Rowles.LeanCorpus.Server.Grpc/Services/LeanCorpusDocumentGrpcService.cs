using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>Implements bulk writes and streaming ingest.</summary>
public sealed class LeanCorpusDocumentGrpcService(IDocumentService documents) : V1.DocumentService.DocumentServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.GetDocumentResponse> GetDocument(V1.GetDocumentRequest request, ServerCallContext context)
    {
        ServiceResult<DocumentResponse> result = await documents.GetAsync(request.IndexName, request.DocumentId, context.CancellationToken).ConfigureAwait(false);
        return new V1.GetDocumentResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Document = GrpcContractMapper.ToGrpc(GrpcContractMapper.Unwrap(result)) };
    }

    /// <inheritdoc />
    public override async Task<V1.MultiGetResponse> MultiGet(V1.MultiGetRequest request, ServerCallContext context)
    {
        ServiceResult<MultiGetResponse> result = await documents.MultiGetAsync(request.IndexName, new MultiGetRequest(request.DocumentIds.ToArray()), context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.DeleteByQueryResponse> DeleteByQuery(V1.DeleteByQueryRequest request, ServerCallContext context)
    {
        ServiceResult<DeleteByQueryResponse> result = await documents.DeleteByQueryAsync(request.IndexName, GrpcContractMapper.ToContract(request), context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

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
                // The batch never reached the service that names requests.
                ack.RequestId = ServerRequestScope.NewRequestId();
                ack.Failure = new V1.ContractFailure
                {
                    Code = exception.Trailers.GetValue(GrpcContractMapper.FailureCodeTrailer) ?? ApiFailureCodes.InvalidRequest,
                    Message = exception.Status.Detail,
                };
                await responseStream.WriteAsync(ack, context.CancellationToken).ConfigureAwait(false);
                continue;
            }

            ServiceResult<BulkDocumentsResponse> result = await documents.BulkAsync(contract, context.CancellationToken).ConfigureAwait(false);
            ack.RequestId = result.Metadata.RequestId;
            if (result.Failure is { Code: ApiFailureCodes.Unauthenticated or ApiFailureCodes.Forbidden } denied)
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
