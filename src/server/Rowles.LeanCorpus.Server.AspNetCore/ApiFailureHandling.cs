using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;

namespace Rowles.LeanCorpus.Server.AspNetCore;

/// <summary>Answers REST requests that fail outside a service call with the same problem body as every other failure.</summary>
public static class ApiFailureHandlingExtensions
{
    /// <summary>The path prefix of the version-one REST API. Everything else in the application keeps its own behaviour.</summary>
    internal static readonly PathString ApiPrefix = new("/v1");

    /// <summary>
    /// Uses the application's exception handler, and gives REST responses without a body, such as an unknown endpoint,
    /// one. Add it before the rest of the pipeline.
    /// </summary>
    /// <remarks>
    /// Malformed requests reach the handler only when <c>RouteHandlerOptions.ThrowOnBadRequest</c> is set.
    /// </remarks>
    public static IApplicationBuilder UseLeanCorpusServerFailures(this IApplicationBuilder application)
    {
        ArgumentNullException.ThrowIfNull(application);
        application.UseExceptionHandler();
        application.UseWhen(
            static context => context.Request.Path.StartsWithSegments(ApiPrefix, StringComparison.OrdinalIgnoreCase),
            static api => api.UseStatusCodePages(static context => FromStatus(context.HttpContext.Response.StatusCode).ExecuteAsync(context.HttpContext)));
        return application;
    }

    internal static IResult FromStatus(int status) => status switch
    {
        StatusCodes.Status401Unauthorized => Failure(ApiFailureCodes.Unauthenticated, "Authentication is required for this operation."),
        StatusCodes.Status403Forbidden => Failure(ApiFailureCodes.Forbidden, "The caller is not authorised to perform this operation."),
        StatusCodes.Status404NotFound => Failure(ApiFailureCodes.EndpointNotFound, "The API has no endpoint at this address."),
        StatusCodes.Status405MethodNotAllowed => Failure(ApiFailureCodes.MethodNotAllowed, "The endpoint does not accept this method. The Allow header lists those it does."),
        StatusCodes.Status413PayloadTooLarge => Failure(ApiFailureCodes.RequestTooLarge, "The request body is larger than the server accepts."),
        StatusCodes.Status415UnsupportedMediaType => Failure(ApiFailureCodes.UnsupportedMediaType, "Send the request body as application/json."),
        >= 500 => ServiceResultHttpExtensions.ToHttpFailure(ApiFailureCodes.InternalError, UnexpectedMessage, status),
        _ => ServiceResultHttpExtensions.ToHttpFailure(ApiFailureCodes.InvalidRequest, "The request is not valid.", status),
    };

    internal const string UnexpectedMessage = "The request failed unexpectedly. The server log has the details under the request identifier.";

    // The framework's status is the category's own, apart from the two that HTTP has a status of its own for.
    private static IResult Failure(string code, string message) => ServiceResultHttpExtensions.ToHttpFailure(code, message, code switch
    {
        ApiFailureCodes.MethodNotAllowed => StatusCodes.Status405MethodNotAllowed,
        ApiFailureCodes.UnsupportedMediaType => StatusCodes.Status415UnsupportedMediaType,
        _ => null,
    });
}

/// <summary>
/// Begins each REST call's request scope, and answers an unexpected exception with a safe failure that names the request
/// the server log describes. It needs nothing from the host.
/// </summary>
internal sealed partial class ApiFailureEndpointFilter(ILogger<ApiFailureEndpointFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ServerRequestScope scope = ServerRequestScope.Begin();
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not BadHttpRequestException && !context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            LogUnexpected(logger, scope.RequestId, exception);
            return ServiceResultHttpExtensions.ToHttpFailure(ApiFailureCodes.InternalError, ApiFailureHandlingExtensions.UnexpectedMessage);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "REST request {RequestId} failed unexpectedly.")]
    internal static partial void LogUnexpected(ILogger logger, string requestId, Exception exception);
}

/// <summary>
/// Answers a REST request that failed before its endpoint ran, or while its answer was being written. It runs only when
/// the host uses the exception handler, as <see cref="ApiFailureHandlingExtensions.UseLeanCorpusServerFailures"/> does.
/// </summary>
internal sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (!httpContext.Request.Path.StartsWithSegments(ApiFailureHandlingExtensions.ApiPrefix, StringComparison.OrdinalIgnoreCase)
            || httpContext.Response.HasStarted
            || httpContext.RequestAborted.IsCancellationRequested)
        {
            return false;
        }
        IResult answer;
        if (exception is BadHttpRequestException { StatusCode: StatusCodes.Status400BadRequest } invalid)
        {
            answer = ServiceResultHttpExtensions.ToHttpFailure(ApiFailureCodes.InvalidRequest, Describe(invalid));
        }
        else if (exception is BadHttpRequestException refused)
        {
            answer = ApiFailureHandlingExtensions.FromStatus(refused.StatusCode);
        }
        else
        {
            ServerRequestScope scope = ServerRequestScope.Begin();
            ApiFailureEndpointFilter.LogUnexpected(logger, scope.RequestId, exception);
            answer = ServiceResultHttpExtensions.ToHttpFailure(ApiFailureCodes.InternalError, ApiFailureHandlingExtensions.UnexpectedMessage);
        }
        await answer.ExecuteAsync(httpContext).ConfigureAwait(false);
        return true;
    }

    /// <summary>Says where the body is wrong; for a route or query value, the framework's message names the parameter.</summary>
    internal static string Describe(BadHttpRequestException exception)
    {
        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is JsonException json)
                return $"The request body is not valid for this endpoint. {JsonFailureText.Describe(json)}";
        }
        return exception.Message;
    }
}
