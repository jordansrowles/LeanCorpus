using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>Implements bounded inspection.</summary>
public sealed class LeanCorpusInspectionGrpcService(IInspectionService service) : V1.InspectionService.InspectionServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.InspectionResponse> Inspect(V1.InspectionRequest request, ServerCallContext context)
    {
        if (!System.Enum.TryParse(request.Resource, ignoreCase: true, out InspectionResource resource) || !System.Enum.IsDefined(resource))
            throw GrpcContractMapper.ToRpcException(new ApiFailure(ApiFailureCodes.InvalidInspectionResource, $"'{request.Resource}' is not an inspection resource."), null);
        InspectionRequest contract = new(resource, request.Limit == 0 ? 100 : request.Limit, request.Arguments);
        ServiceResult<InspectionResponse> result = await service.InspectAsync(request.IndexName, contract, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.TermsInspectionResponse> InspectTerms(V1.TermsInspectionRequest request, ServerCallContext context)
    {
        ServiceResult<TermsInspectionResponse> result = await service.InspectTermsAsync(request.IndexName, GrpcContractMapper.ToContract(request), context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task StreamTerms(V1.TermsInspectionRequest request, IServerStreamWriter<V1.TermsInspectionResponse> responseStream, ServerCallContext context)
    {
        // Each page is a separate, separately audited inspection, so a slow reader never holds an index lease.
        TermsInspectionRequest page = GrpcContractMapper.ToContract(request);
        while (true)
        {
            ServiceResult<TermsInspectionResponse> result = await service.InspectTermsAsync(request.IndexName, page, context.CancellationToken).ConfigureAwait(false);
            TermsInspectionResponse value = GrpcContractMapper.Unwrap(result);
            await responseStream.WriteAsync(GrpcContractMapper.ToGrpc(result.Metadata, value), context.CancellationToken).ConfigureAwait(false);
            if (value.NextAfter is not { } next)
                return;
            page = page with { After = next };
        }
    }

    /// <inheritdoc />
    public override async Task<V1.PostingsInspectionResponse> InspectPostings(V1.PostingsInspectionRequest request, ServerCallContext context)
    {
        ServiceResult<PostingsInspectionResponse> result = await service.InspectPostingsAsync(request.IndexName, GrpcContractMapper.ToContract(request), context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task StreamPostings(V1.PostingsInspectionRequest request, IServerStreamWriter<V1.PostingsInspectionResponse> responseStream, ServerCallContext context)
    {
        PostingsInspectionRequest page = GrpcContractMapper.ToContract(request);
        while (true)
        {
            ServiceResult<PostingsInspectionResponse> result = await service.InspectPostingsAsync(request.IndexName, page, context.CancellationToken).ConfigureAwait(false);
            PostingsInspectionResponse value = GrpcContractMapper.Unwrap(result);
            await responseStream.WriteAsync(GrpcContractMapper.ToGrpc(result.Metadata, value), context.CancellationToken).ConfigureAwait(false);
            if (value.NextAfterDocument is not { } next)
                return;
            page = page with { AfterDocument = next };
        }
    }

    /// <inheritdoc />
    public override async Task<V1.DocumentInspectionResponse> InspectDocument(V1.DocumentInspectionRequest request, ServerCallContext context)
    {
        ServiceResult<DocumentInspectionResponse> result = await service.InspectDocumentAsync(request.IndexName, request.DocumentId, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.CommitInspectionResponse> InspectCommit(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<CommitInspectionResponse> result = await service.InspectCommitAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.FieldStatisticsResponse> InspectFieldStatistics(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<FieldStatisticsResponse> result = await service.InspectFieldStatisticsAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }
}
