using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc.Filters;
using Rowles.LeanCorpus.AdminUI;

namespace Rowles.LeanCorpus.Studio;

/// <summary>
/// Adds browser hardening headers to every Studio and Admin UI page (ADR-S008). Studio ships no scripts, so the policy
/// forbids them outright, and its style blocks are allowed only by a nonce issued for each response.
/// </summary>
internal sealed class StudioSecurityHeadersFilter : IResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        string nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        context.HttpContext.Items[LeanCorpusStyleNonce.ItemKey] = nonce;
        var headers = context.HttpContext.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy(nonce);
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    internal static string ContentSecurityPolicy(string nonce) =>
        $"default-src 'none'; style-src 'nonce-{nonce}'; img-src 'self' data:; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
}
