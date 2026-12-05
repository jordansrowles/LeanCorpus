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
            throw GrpcContractMapper.ToRpcException(new ApiFailure("invalid_inspection_resource", $"'{request.Resource}' is not an inspection resource."), null);
        InspectionRequest contract = new(resource, request.Limit == 0 ? 100 : request.Limit, request.Arguments);
        ServiceResult<InspectionResponse> result = await service.InspectAsync(request.IndexName, contract, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }
}
