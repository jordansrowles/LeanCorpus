using Microsoft.AspNetCore.Http;

namespace Rowles.LeanCorpus.Server.Studio.Hosting;

/// <summary>
/// Adds browser hardening headers, including the Content Security Policy, to every Studio document (ADR-S008).
/// </summary>
/// <remarks>
/// <para>
/// Studio runs only its own and the Fluent UI library's scripts, all served from the same origin, and talks to the
/// server over a same-origin WebSocket. Scripts are limited to same-origin files; no inline script or event handler can
/// run. No script element needs a nonce, so none is issued.
/// </para>
/// <para>
/// Styles allow inline use. Fluent UI Blazor sets style attributes on the elements it renders and adds style
/// elements at run time without a nonce, so a nonce or hash cannot cover them; a policy without
/// <c>'unsafe-inline'</c> for styles leaves the page unstyled and broken. Injected styles cannot run code, and all
/// user content is rendered as text, never as markup. The exception is recorded in ADR-S008.
/// </para>
/// </remarks>
internal sealed class StudioSecurityHeaders(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments(LeanCorpusStudioServiceCollectionExtensions.BasePath, StringComparison.OrdinalIgnoreCase))
        {
            IHeaderDictionary headers = context.Response.Headers;
            // 'unsafe-inline' is for styles only: Fluent UI sets inline style attributes (ADR-S008). Scripts come only from the host.
            headers.ContentSecurityPolicy = ContentSecurityPolicy; // NOSONAR S7039
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            // The values antiforgery sets on pages with forms; setting anything else makes it override them and log a
            // warning on every response.
            headers.CacheControl = "no-cache, no-store";
            headers.Pragma = "no-cache";
        }
        return next(context);
    }

    internal const string ContentSecurityPolicy =
        "default-src 'none'; " +
        "script-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; " +
        "font-src 'self'; " +
        "connect-src 'self'; " +
        "form-action 'self'; " +
        "frame-ancestors 'none'; " +
        "base-uri 'self'; " +
        "object-src 'none'";
}
