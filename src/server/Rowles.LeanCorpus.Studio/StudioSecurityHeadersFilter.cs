using Microsoft.AspNetCore.Mvc.Filters;

namespace Rowles.LeanCorpus.Studio;

/// <summary>
/// Adds browser hardening headers to every Studio and Admin UI page (ADR-S008). Studio ships no scripts, so the policy
/// forbids them outright; inline style blocks are the only relaxation.
/// </summary>
internal sealed class StudioSecurityHeadersFilter : IResultFilter
{
    internal const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    public void OnResultExecuting(ResultExecutingContext context)
    {
        var headers = context.HttpContext.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
