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

    /// <summary>Cookie sign-in used by Studio: ASP.NET Core Identity's application scheme.</summary>
    public static string CookieScheme => IdentityConstants.ApplicationScheme;
}
