using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Rowles.LeanCorpus.Server.AspNetCore;

namespace Rowles.LeanCorpus.Server.Security.Hosting;

/// <summary>
/// Refuses changes over REST that another site asks for with a signed-in user's session cookie. The cookie is
/// SameSite Strict, but browsers count other ports of the host and sibling domains as the same site, and still send it.
/// </summary>
internal sealed class CrossOriginSessionGuard(RequestDelegate next)
{
    private static readonly PathString ApiPrefix = new("/v1");

    /// <summary>Answers a refused request with the standard failure, and passes every other request on.</summary>
    /// <param name="context">The request, after authentication.</param>
    public Task InvokeAsync(HttpContext context) =>
        IsRefused(context)
            ? ServiceResultHttpExtensions.ToHttpFailure(ApiFailureCodes.Forbidden, "A signed-in session cannot make changes for another site. Use an API key.").ExecuteAsync(context)
            : next(context);

    private static bool IsRefused(HttpContext context)
    {
        HttpRequest request = context.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method)
            || !request.Path.StartsWithSegments(ApiPrefix, StringComparison.OrdinalIgnoreCase)
            || !context.User.Identities.Any(static identity => identity.IsAuthenticated && identity.AuthenticationType == IdentityConstants.ApplicationScheme))
        {
            return false;
        }

        // Browsers set this themselves and scripts cannot change it, but only send it to HTTPS and loopback addresses.
        string? site = request.Headers["Sec-Fetch-Site"].FirstOrDefault();
        if (!string.IsNullOrEmpty(site))
            return site is not ("same-origin" or "none");

        // Browsers send Origin with every request that is not a GET or HEAD. Without either header, no browser sent it.
        string? origin = request.Headers.Origin.FirstOrDefault();
        return !string.IsNullOrEmpty(origin)
            && !(Uri.TryCreate(origin, UriKind.Absolute, out Uri? address) && string.Equals(address.Authority, Authority(request), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The requested host in the form <see cref="Uri.Authority"/> uses, which leaves out a default port.</summary>
    private static string? Authority(HttpRequest request)
        => Uri.TryCreate($"{request.Scheme}://{request.Host.Value}", UriKind.Absolute, out Uri? address) ? address.Authority : null;
}
