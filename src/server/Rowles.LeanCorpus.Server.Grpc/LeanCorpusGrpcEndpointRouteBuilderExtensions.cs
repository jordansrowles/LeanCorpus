using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Rowles.LeanCorpus.Server.Grpc.Services;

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
        endpoints.MapGrpcService<LeanCorpusOperationGrpcService>();
        endpoints.MapGrpcService<LeanCorpusDiagnosticsGrpcService>();
        endpoints.MapGrpcService<LeanCorpusHealthGrpcService>();
        return endpoints;
    }
}
