using Microsoft.AspNetCore.Identity;

namespace Rowles.LeanCorpus.Server.Security.Authentication;

/// <summary>Authentication scheme names used by Server-owned security.</summary>
public static class LeanCorpusAuthenticationDefaults
{
    /// <summary>The default policy scheme. It forwards to <see cref="ApiKeyScheme"/> or <see cref="CookieScheme"/>.</summary>
    public const string Scheme = "LeanCorpus";

    /// <summary>API keys presented as <c>Authorization: ApiKey &lt;key&gt;</c> (gRPC metadata or HTTP header).</summary>
    public const string ApiKeyScheme = "LeanCorpusApiKey";

    /// <summary>The <c>Authorization</c> header prefix for API keys.</summary>
    public const string ApiKeyAuthorizationPrefix = "ApiKey ";

    /// <summary>
    /// The <c>HttpContext.Items</c> key under which a refused API key's reason is kept for the audit record, such as
    /// "API key 'k1' was revoked". It never holds a secret.
    /// </summary>
    internal const string ApiKeyRejectionItem = "LeanCorpus.ApiKeyRejection";

    /// <summary>Cookie sign-in used by Studio: ASP.NET Core Identity's application scheme.</summary>
    public static string CookieScheme => IdentityConstants.ApplicationScheme;
}
