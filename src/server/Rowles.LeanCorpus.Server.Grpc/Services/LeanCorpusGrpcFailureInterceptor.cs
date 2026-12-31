using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Logging;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>
/// Ends every failed call with a LeanCorpus failure in its trailers: an unexpected exception becomes a safe
/// <c>internal_error</c> whose cause is in the server log, and every failure names its request.
/// </summary>
internal sealed partial class LeanCorpusGrpcFailureInterceptor(ILogger<LeanCorpusGrpcFailureInterceptor> logger) : Interceptor
{
    /// <inheritdoc />
    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation) =>
        GuardAsync(context, () => continuation(request, context));

    /// <inheritdoc />
    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream, ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation) =>
        GuardAsync(context, () => continuation(requestStream, context));

    /// <inheritdoc />
    public override Task ServerStreamingServerHandler<TRequest, TResponse>(TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation) =>
        GuardAsync(context, () => AsResult(continuation(request, responseStream, context)));

    /// <inheritdoc />
    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation) =>
        GuardAsync(context, () => AsResult(continuation(requestStream, responseStream, context)));

    private static async Task<bool> AsResult(Task call)
    {
        await call.ConfigureAwait(false);
        return true;
    }

    private async Task<T> GuardAsync<T>(ServerCallContext context, Func<Task<T>> call)
    {
        ServerRequestScope scope = ServerRequestScope.Begin();
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (RpcException exception)
        {
            // A request refused while it was being read never reached the service that names requests.
            if (exception.Trailers.Get(GrpcContractMapper.FailureCodeTrailer) is not null && exception.Trailers.Get(GrpcContractMapper.RequestIdTrailer) is null)
                exception.Trailers.Add(GrpcContractMapper.RequestIdTrailer, scope.RequestId);
            throw;
        }
        catch (Exception exception) when (context.CancellationToken.IsCancellationRequested)
        {
            // The caller has gone or its deadline has passed; an error of the server's own is still worth a line.
            if (exception is not (OperationCanceledException or IOException))
                LogUnexpected(logger, context.Method, scope.RequestId, exception);
            throw GrpcContractMapper.ToRpcException(new ApiFailure(ApiFailureCodes.RequestCancelled, "The caller cancelled the request or its deadline passed."), scope.RequestId);
        }
        catch (Exception exception)
        {
            LogUnexpected(logger, context.Method, scope.RequestId, exception);
            throw GrpcContractMapper.ToRpcException(new ApiFailure(ApiFailureCodes.InternalError, "The request failed unexpectedly. The server log has the details under the request identifier."), scope.RequestId);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "gRPC call {Method}, request {RequestId}, failed unexpectedly.")]
    private static partial void LogUnexpected(ILogger logger, string method, string requestId, Exception exception);
}
