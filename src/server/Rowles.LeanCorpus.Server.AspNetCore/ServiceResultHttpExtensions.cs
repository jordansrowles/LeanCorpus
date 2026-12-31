using Microsoft.AspNetCore.Http;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.AspNetCore;

/// <summary>Converts transport-neutral service results into HTTP responses.</summary>
internal static class ServiceResultHttpExtensions
{
    /// <summary>The page that documents every code, each under its own anchor.</summary>
    private const string ErrorPage = "https://leancorpus.com/server/11-errors.html";

    internal static IResult ToHttpResult<T>(this ServiceResult<T> result) => result.Failure is { } failure
        ? new FailureHttpResult(failure, result.Metadata.RequestId, StatusCode(failure.Code))
        : new SuccessHttpResult<T>(result);

    /// <summary>Answers a request that failed in the transport, before or outside a service call.</summary>
    /// <param name="code">The failure code.</param>
    /// <param name="message">What was wrong, safe for the caller.</param>
    /// <param name="status">The status, when the framework already chose one; otherwise the code's own.</param>
    internal static IResult ToHttpFailure(string code, string message, int? status = null) =>
        new FailureHttpResult(new ApiFailure(code, message), ServerRequestScope.Current?.RequestId ?? ServerRequestScope.NewRequestId(), status ?? StatusCode(code));

    /// <summary>The HTTP status of a failure code. Every category has one, and a code nobody knows is a server failure.</summary>
    internal static int StatusCode(string code) => ApiFailureCatalog.CategoryOf(code) switch
    {
        ApiFailureCategory.Validation or ApiFailureCategory.ConfirmationRequired => StatusCodes.Status400BadRequest,
        ApiFailureCategory.Unauthenticated => StatusCodes.Status401Unauthorized,
        ApiFailureCategory.Forbidden => StatusCodes.Status403Forbidden,
        ApiFailureCategory.NotFound => StatusCodes.Status404NotFound,
        ApiFailureCategory.AlreadyExists or ApiFailureCategory.Precondition or ApiFailureCategory.Conflict => StatusCodes.Status409Conflict,
        ApiFailureCategory.TooLarge => StatusCodes.Status413PayloadTooLarge,
        ApiFailureCategory.Unsupported => StatusCodes.Status422UnprocessableEntity,
        ApiFailureCategory.CapacityReached => StatusCodes.Status429TooManyRequests,
        ApiFailureCategory.Unavailable or ApiFailureCategory.Timeout or ApiFailureCategory.Cancelled => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status500InternalServerError
    };

    private static void WriteHeaders(HttpContext httpContext, string requestId, string apiVersion)
    {
        httpContext.Response.Headers["X-Request-ID"] = requestId;
        httpContext.Response.Headers["X-API-Version"] = apiVersion;
    }

    private sealed class SuccessHttpResult<T>(ServiceResult<T> result) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            WriteHeaders(httpContext, result.Metadata.RequestId, result.Metadata.ApiVersion);
            await httpContext.Response.WriteAsJsonAsync(result, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }

    private sealed class FailureHttpResult(ApiFailure failure, string requestId, int statusCode) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            WriteHeaders(httpContext, requestId, ServerApiVersions.V1);
            ApiFailureDefinition? known = ApiFailureCatalog.Find(failure.Code);
            ServerProblem problem = new(
                known is null ? "about:blank" : $"{ErrorPage}#{known.Code}",
                known?.Title ?? "The request failed.",
                statusCode,
                failure.Message,
                failure.Code,
                failure.Retryable,
                requestId,
                failure.Details);
            await httpContext.Response.WriteAsJsonAsync(problem, ServerProblemJsonContext.Default.ServerProblem, "application/problem+json", httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
