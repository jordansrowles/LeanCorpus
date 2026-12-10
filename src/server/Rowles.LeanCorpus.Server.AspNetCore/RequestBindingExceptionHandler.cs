using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Rowles.LeanCorpus.Server.AspNetCore;

/// <summary>
/// Answers a LeanCorpus REST request whose route values, query string or JSON body could not be bound with the
/// standard failure envelope, code <c>invalid_request</c>, instead of an empty 400. It runs only when the host uses
/// <c>UseExceptionHandler</c> and sets <c>RouteHandlerOptions.ThrowOnBadRequest</c>, which the reference host does.
/// </summary>
internal sealed class RequestBindingExceptionHandler : IExceptionHandler
{
    /// <summary>The path prefix of the version-one REST API.</summary>
    private static readonly PathString ApiPrefix = new("/v1");

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not BadHttpRequestException badRequest
            || badRequest.StatusCode != StatusCodes.Status400BadRequest
            || !httpContext.Request.Path.StartsWithSegments(ApiPrefix)
            || httpContext.Response.HasStarted)
        {
            return false;
        }
        await ServiceResultHttpExtensions.ToHttpFailure("invalid_request", Describe(badRequest)).ExecuteAsync(httpContext).ConfigureAwait(false);
        return true;
    }

    /// <summary>Names the JSON location that failed when the body was the problem; the framework message otherwise.</summary>
    internal static string Describe(BadHttpRequestException exception)
    {
        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is JsonException json)
            {
                string location = string.IsNullOrEmpty(json.Path) ? "the request body" : $"'{json.Path}'";
                return $"The request body is not valid JSON for this endpoint at {location}: {json.Message}";
            }
        }
        return exception.Message;
    }
}
