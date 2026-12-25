using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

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
