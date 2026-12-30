using Microsoft.AspNetCore.Identity;
using Rowles.LeanCorpus.Server.Security.Authentication;
using Rowles.LeanCorpus.Server.Security.Models;

namespace Rowles.LeanCorpus.Server.Security;

/// <summary>
/// Local user management and sign-in for Studio, delegating to ASP.NET Core Identity. Identity hashes and verifies
/// passwords, enforces the password policy and lockout, and owns the security stamp that ends sessions when a
/// user's password or role changes. This service adds the fixed roles, the user name rule and first-run setup.
/// </summary>
public sealed class LeanCorpusUserService(
    UserManager<LeanCorpusUser> users,
    SignInManager<LeanCorpusUser> signIn,
    IPasswordHasher<LeanCorpusUser> hasher,
    LeanCorpusSecurityService security)
{
    private static readonly LeanCorpusUser UnknownUser = new() { Id = "user:unknown", UserName = "unknown" };
    private static string? s_unknownUserHash;

    /// <summary>Gets the security options in effect.</summary>
    public LeanCorpusSecurityOptions Options => security.Options;

    /// <summary>Lists users.</summary>
    public IReadOnlyList<SecurityUserSummary> ListUsers() => security.ListUsers();

    /// <summary>Creates a local user.</summary>
    public async Task<SecurityResult> CreateUserAsync(string userName, string password, string role)
    {
        if (!IsValidUserName(userName))
            return SecurityResult.Fail("User names are 1 to 64 characters: letters, digits, '.', '_', '-' or '@'.");
        if (LeanCorpusRoles.Normalise(role) is not { } canonicalRole)
            return SecurityResult.Fail("The role is not recognised.");
        LeanCorpusUser user = new()
        {
            Id = LeanCorpusUser.IdFor(userName),
            UserName = userName,
            Role = canonicalRole,
            CreatedUtc = DateTimeOffset.UtcNow,
        };
        return From(await users.CreateAsync(user, password ?? string.Empty).ConfigureAwait(false));
    }

    /// <summary>Changes a user's role and ends their sessions. The last administrator cannot be demoted.</summary>
    public async Task<SecurityResult> SetRoleAsync(string userName, string role)
    {
        if (LeanCorpusRoles.Normalise(role) is not { } canonicalRole)
            return SecurityResult.Fail("The role is not recognised.");
        if (await FindAsync(userName).ConfigureAwait(false) is not { } user)
            return SecurityResult.Fail("The user does not exist.");
        if (user.Role == canonicalRole)
            return SecurityResult.Ok;
        user.Role = canonicalRole;
        return From(await users.UpdateSecurityStampAsync(user).ConfigureAwait(false));
    }

    /// <summary>Sets a new password, which ends the user's sessions, and clears any lockout.</summary>
    public async Task<SecurityResult> SetPasswordAsync(string userName, string password)
    {
        if (await FindAsync(userName).ConfigureAwait(false) is not { } user)
            return SecurityResult.Fail("The user does not exist.");
        string token = await users.GeneratePasswordResetTokenAsync(user).ConfigureAwait(false);
        IdentityResult reset = await users.ResetPasswordAsync(user, token, password ?? string.Empty).ConfigureAwait(false);
        if (!reset.Succeeded)
            return From(reset);
        if (user.LockoutEnd is not null)
        {
            IdentityResult unlocked = await users.SetLockoutEndDateAsync(user, null).ConfigureAwait(false);
            if (!unlocked.Succeeded)
                return From(unlocked);
        }
        return From(await users.ResetAccessFailedCountAsync(user).ConfigureAwait(false));
    }

    /// <summary>Ends a user's lockout and clears their failed sign-in count without changing their password.</summary>
    public async Task<SecurityResult> UnlockUserAsync(string userName)
    {
        if (await FindAsync(userName).ConfigureAwait(false) is not { } user)
            return SecurityResult.Fail("The user does not exist.");
        IdentityResult unlocked = await users.SetLockoutEndDateAsync(user, null).ConfigureAwait(false);
        if (!unlocked.Succeeded)
            return From(unlocked);
        return From(await users.ResetAccessFailedCountAsync(user).ConfigureAwait(false));
    }

    /// <summary>Deletes a user. The last administrator cannot be deleted.</summary>
    public async Task<SecurityResult> DeleteUserAsync(string userName)
    {
        if (await FindAsync(userName).ConfigureAwait(false) is not { } user)
            return SecurityResult.Fail("The user does not exist.");
        return From(await users.DeleteAsync(user).ConfigureAwait(false));
    }

    /// <summary>Verifies a password with Identity's lockout and, when it succeeds, signs the user in with the Studio cookie.</summary>
    public async Task<SignInOutcome> PasswordSignInAsync(string userName, string password)
    {
        LeanCorpusUser? user = await FindAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            // Spend comparable time on unknown users so that timing does not reveal which names exist.
            hasher.VerifyHashedPassword(UnknownUser, s_unknownUserHash ??= hasher.HashPassword(UnknownUser, "unknown-user-placeholder"), password ?? string.Empty);
            return new SignInOutcome(false, false, null);
        }

        SignInResult result = await signIn.PasswordSignInAsync(user, password ?? string.Empty, isPersistent: false, lockoutOnFailure: true).ConfigureAwait(false);
        return new SignInOutcome(result.Succeeded, result.IsLockedOut, result.Succeeded ? user.Role : null);
    }

    /// <summary>
    /// Returns the audit subject of a user, or <see langword="null"/> when no such user exists. A name that was typed
    /// into a sign-in form belongs in the audit log only when it is a user's: people also type passwords there.
    /// </summary>
    public async Task<string?> FindSubjectAsync(string userName) => (await FindAsync(userName).ConfigureAwait(false))?.Id;

    /// <summary>Signs the current user out of Studio.</summary>
    public Task SignOutAsync() => signIn.SignOutAsync();

    /// <summary>Consumes the first-run setup token and creates the first administrator.</summary>
    public Task<SecurityResult> CompleteSetupAsync(string token, string userName, string password) =>
        security.CompleteSetupAsync(token, () => CreateUserAsync(userName, password, LeanCorpusRoles.Administrator));

    private async Task<LeanCorpusUser?> FindAsync(string? userName) =>
        string.IsNullOrWhiteSpace(userName) ? null : await users.FindByNameAsync(userName).ConfigureAwait(false);

    private static SecurityResult From(IdentityResult result) => result.Succeeded
        ? SecurityResult.Ok
        : SecurityResult.Fail(string.Join(" ", result.Errors.Select(static error => error.Description)));

    private static bool IsValidUserName(string? userName) =>
        !string.IsNullOrEmpty(userName) && userName.Length <= 64
        && userName.All(static value => char.IsAsciiLetterOrDigit(value) || value is '.' or '_' or '-' or '@');
}
