using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Rowles.LeanCorpus.Server.Security.Authentication;

/// <summary>Adds the user's fixed role to the claims Identity writes into the Studio cookie.</summary>
public sealed class LeanCorpusUserClaimsPrincipalFactory(UserManager<LeanCorpusUser> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<LeanCorpusUser>(users, options)
{
    /// <inheritdoc />
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(LeanCorpusUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        ClaimsIdentity identity = await base.GenerateClaimsAsync(user).ConfigureAwait(false);
        identity.AddClaim(new Claim(Options.ClaimsIdentity.RoleClaimType, user.Role));
        return identity;
    }
}
