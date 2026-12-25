using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Security;

namespace Rowles.LeanCorpus.Server.Studio.Authentication;

/// <summary>
/// Confirms before each Studio action that the signed-in user still exists with the same security stamp. Identity
/// changes the stamp when a password or role changes, so a change made in another tab denies the next action.
/// </summary>
internal sealed class StudioCallerValidator(UserManager<LeanCorpusUser> users, IOptions<IdentityOptions> identity) : ILeanCorpusAdminCallerValidator
{
    public async ValueTask<bool> IsCurrentAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principal);
        cancellationToken.ThrowIfCancellationRequested();
        LeanCorpusUser? user = await users.GetUserAsync(principal).ConfigureAwait(false);
        if (user is null)
            return false;
        if (!users.SupportsUserSecurityStamp)
            return true;
        string? presented = principal.FindFirstValue(identity.Value.ClaimsIdentity.SecurityStampClaimType);
        string current = await users.GetSecurityStampAsync(user).ConfigureAwait(false);
        return presented is not null && string.Equals(presented, current, StringComparison.Ordinal);
    }
}
