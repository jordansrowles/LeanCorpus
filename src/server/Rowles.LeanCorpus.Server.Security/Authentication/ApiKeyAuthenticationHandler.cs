using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Rowles.LeanCorpus.Server.Security.Authentication;

/// <summary>Authenticates <c>Authorization: ApiKey &lt;key&gt;</c> on REST requests and gRPC calls.</summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    LeanCorpusSecurityService security)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization.FirstOrDefault();
        if (header is null || !header.StartsWith(LeanCorpusAuthenticationDefaults.ApiKeyAuthorizationPrefix, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());
        string presented = header[LeanCorpusAuthenticationDefaults.ApiKeyAuthorizationPrefix.Length..].Trim();
        VerifiedPrincipal? principal = security.VerifyApiKey(presented, out string? rejection);
        if (principal is null)
        {
            // The caller still sees one generic failure; the audit record says which credential was refused and why.
            Context.Items[LeanCorpusAuthenticationDefaults.ApiKeyRejectionItem] = rejection;
            return Task.FromResult(AuthenticateResult.Fail("The API key is not valid, has expired or was revoked."));
        }
        ClaimsIdentity identity = new(
            [
                new Claim(ClaimTypes.NameIdentifier, principal.SubjectId),
                new Claim(ClaimTypes.Name, principal.DisplayName),
                new Claim(ClaimTypes.Role, principal.Role),
            ],
            Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
