using Grpc.AspNetCore.Server;
using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.Server.Grpc.Services;

namespace Rowles.LeanCorpus.Server.Grpc;

/// <summary>Registers the version-one gRPC services.</summary>
public static class LeanCorpusGrpcServiceCollectionExtensions
{
    /// <summary>
    /// Adds gRPC and gives the LeanCorpus services their failure handling, so an unexpected exception reaches the caller
    /// as a safe failure with a request identifier. The application's own gRPC services are not affected.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The builder from <c>AddGrpc</c>, to configure gRPC further.</returns>
    public static IGrpcServerBuilder AddLeanCorpusServerGrpc(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddGrpc()
            .AddServiceOptions<LeanCorpusSearchGrpcService>(static options => options.Interceptors.Add<LeanCorpusGrpcFailureInterceptor>())
            .AddServiceOptions<LeanCorpusDocumentGrpcService>(static options => options.Interceptors.Add<LeanCorpusGrpcFailureInterceptor>())
            .AddServiceOptions<LeanCorpusIndexGrpcService>(static options => options.Interceptors.Add<LeanCorpusGrpcFailureInterceptor>())
            .AddServiceOptions<LeanCorpusInspectionGrpcService>(static options => options.Interceptors.Add<LeanCorpusGrpcFailureInterceptor>())
            .AddServiceOptions<LeanCorpusOperationGrpcService>(static options => options.Interceptors.Add<LeanCorpusGrpcFailureInterceptor>())
            .AddServiceOptions<LeanCorpusDiagnosticsGrpcService>(static options => options.Interceptors.Add<LeanCorpusGrpcFailureInterceptor>())
            .AddServiceOptions<LeanCorpusHealthGrpcService>(static options => options.Interceptors.Add<LeanCorpusGrpcFailureInterceptor>());
    }
}
