using System.Security.Claims;

namespace Rowles.LeanCorpus.Server.AdminUI.Hosting;

/// <summary>
/// Confirms that a signed-in user is still current before each Admin UI action, for hosts that can revoke access while
/// a live connection stays open.
/// </summary>
/// <remarks>
/// A user's principal is fixed when the interactive connection starts. A host that can delete users, change roles or
/// change passwords registers a validator that checks the principal against its own user store, so a change in
/// another tab denies the next action rather than waiting for the connection to end.
/// </remarks>
public interface ILeanCorpusAdminCallerValidator
{
    /// <summary>Returns whether the principal still describes a current user with the same rights.</summary>
    ValueTask<bool> IsCurrentAsync(ClaimsPrincipal principal, CancellationToken cancellationToken);
}
