using Microsoft.AspNetCore.Identity;

namespace Rowles.LeanCorpus.Server.Security.Storage;

/// <summary>
/// ASP.NET Core Identity user store over the security document. Identity owns hashing, validation, lockout and
/// security stamps; this store only persists users. Updates use optimistic concurrency on
/// <see cref="LeanCorpusUser.ConcurrencyStamp"/>, and no change may leave the server without an administrator.
/// </summary>
internal sealed class LeanCorpusUserStore(LeanCorpusSecurityService security, IdentityErrorDescriber errors) :
    IUserPasswordStore<LeanCorpusUser>,
    IUserSecurityStampStore<LeanCorpusUser>,
    IUserLockoutStore<LeanCorpusUser>
{
    internal const string LastAdministratorCode = "LastAdministrator";
    private readonly SecurityStore _store = security.Store;

    public Task<IdentityResult> CreateAsync(LeanCorpusUser user, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(user);
        IdentityResult result = _store.Update(document =>
        {
            if (document.Users.Any(existing => string.Equals(existing.Id, user.Id, StringComparison.Ordinal)
                || string.Equals(existing.NormalizedUserName, user.NormalizedUserName, StringComparison.Ordinal)))
                return (document, IdentityResult.Failed(errors.DuplicateUserName(user.UserName)));
            user.ConcurrencyStamp = NewConcurrencyStamp();
            return (document with { Users = [.. document.Users, ToStored(user)] }, IdentityResult.Success);
        });
        return Task.FromResult(result);
    }

    public Task<IdentityResult> UpdateAsync(LeanCorpusUser user, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(user);
        IdentityResult result = _store.Update(document =>
        {
            StoredUser? current = Find(document, user.Id);
            if (current is null || !string.Equals(current.ConcurrencyStamp, user.ConcurrencyStamp, StringComparison.Ordinal))
                return (document, IdentityResult.Failed(errors.ConcurrencyFailure()));
            string stamp = NewConcurrencyStamp();
            StoredUser[] users = document.Users.Select(existing => ReferenceEquals(existing, current) ? ToStored(user) with { ConcurrencyStamp = stamp } : existing).ToArray();
            if (RemovesLastAdministrator(document.Users, users))
                return (document, LastAdministrator());
            user.ConcurrencyStamp = stamp;
            return (document with { Users = users }, IdentityResult.Success);
        });
        return Task.FromResult(result);
    }

    public Task<IdentityResult> DeleteAsync(LeanCorpusUser user, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(user);
        IdentityResult result = _store.Update(document =>
        {
            StoredUser? current = Find(document, user.Id);
            if (current is null || !string.Equals(current.ConcurrencyStamp, user.ConcurrencyStamp, StringComparison.Ordinal))
                return (document, IdentityResult.Failed(errors.ConcurrencyFailure()));
            StoredUser[] users = document.Users.Where(existing => !ReferenceEquals(existing, current)).ToArray();
            if (RemovesLastAdministrator(document.Users, users))
                return (document, LastAdministrator());
            return (document with { Users = users }, IdentityResult.Success);
        });
        return Task.FromResult(result);
    }

    public Task<LeanCorpusUser?> FindByIdAsync(string userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StoredUser? stored = Find(_store.Current, userId);
        return Task.FromResult(stored is null ? null : ToUser(stored));
    }

    public Task<LeanCorpusUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StoredUser? stored = _store.Current.Users.FirstOrDefault(user => string.Equals(user.NormalizedUserName, normalizedUserName, StringComparison.Ordinal));
        return Task.FromResult(stored is null ? null : ToUser(stored));
    }

    public Task<string> GetUserIdAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get(user, cancellationToken, user.Id);

    public Task<string?> GetUserNameAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get<string?>(user, cancellationToken, user.UserName);

    public Task SetUserNameAsync(LeanCorpusUser user, string? userName, CancellationToken cancellationToken) =>
        Set(user, cancellationToken, () => user.UserName = userName ?? string.Empty);

    public Task<string?> GetNormalizedUserNameAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get(user, cancellationToken, user.NormalizedUserName);

    public Task SetNormalizedUserNameAsync(LeanCorpusUser user, string? normalizedName, CancellationToken cancellationToken) =>
        Set(user, cancellationToken, () => user.NormalizedUserName = normalizedName);

    public Task SetPasswordHashAsync(LeanCorpusUser user, string? passwordHash, CancellationToken cancellationToken) =>
        Set(user, cancellationToken, () => user.PasswordHash = passwordHash);

    public Task<string?> GetPasswordHashAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get(user, cancellationToken, user.PasswordHash);

    public Task<bool> HasPasswordAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get(user, cancellationToken, user.PasswordHash is not null);

    public Task SetSecurityStampAsync(LeanCorpusUser user, string stamp, CancellationToken cancellationToken) =>
        Set(user, cancellationToken, () => user.SecurityStamp = stamp);

    public Task<string?> GetSecurityStampAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get(user, cancellationToken, user.SecurityStamp);

    public Task<DateTimeOffset?> GetLockoutEndDateAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get(user, cancellationToken, user.LockoutEnd);

    public Task SetLockoutEndDateAsync(LeanCorpusUser user, DateTimeOffset? lockoutEnd, CancellationToken cancellationToken) =>
        Set(user, cancellationToken, () => user.LockoutEnd = lockoutEnd);

    public Task<int> IncrementAccessFailedCountAsync(LeanCorpusUser user, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(user);
        return Task.FromResult(++user.AccessFailedCount);
    }

    public Task ResetAccessFailedCountAsync(LeanCorpusUser user, CancellationToken cancellationToken) =>
        Set(user, cancellationToken, () => user.AccessFailedCount = 0);

    public Task<int> GetAccessFailedCountAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get(user, cancellationToken, user.AccessFailedCount);

    public Task<bool> GetLockoutEnabledAsync(LeanCorpusUser user, CancellationToken cancellationToken) => Get(user, cancellationToken, user.LockoutEnabled);

    public Task SetLockoutEnabledAsync(LeanCorpusUser user, bool enabled, CancellationToken cancellationToken) =>
        Set(user, cancellationToken, () => user.LockoutEnabled = enabled);

    public void Dispose()
    {
    }

    internal static LeanCorpusUser ToUser(StoredUser stored) => new()
    {
        Id = stored.Id,
        UserName = stored.UserName,
        NormalizedUserName = stored.NormalizedUserName,
        PasswordHash = stored.PasswordHash,
        SecurityStamp = stored.SecurityStamp,
        ConcurrencyStamp = stored.ConcurrencyStamp,
        Role = stored.Role,
        CreatedUtc = stored.CreatedUtc,
        AccessFailedCount = stored.AccessFailedCount,
        LockoutEnabled = stored.LockoutEnabled,
        LockoutEnd = stored.LockoutEnd,
    };

    private static StoredUser ToStored(LeanCorpusUser user) => new(
        user.Id,
        user.UserName,
        user.NormalizedUserName ?? throw new InvalidOperationException("Identity did not normalise the user name."),
        user.PasswordHash,
        user.SecurityStamp,
        user.ConcurrencyStamp,
        user.Role,
        user.CreatedUtc,
        user.AccessFailedCount,
        user.LockoutEnabled,
        user.LockoutEnd);

    private static StoredUser? Find(SecurityDocument document, string? id) =>
        document.Users.FirstOrDefault(user => string.Equals(user.Id, id, StringComparison.Ordinal));

    private static bool RemovesLastAdministrator(IReadOnlyList<StoredUser> before, IReadOnlyList<StoredUser> after) =>
        before.Any(IsAdministrator) && !after.Any(IsAdministrator);

    private static bool IsAdministrator(StoredUser user) => user.Role == LeanCorpusRoles.Administrator;

    private static IdentityResult LastAdministrator() => IdentityResult.Failed(new IdentityError
    {
        Code = LastAdministratorCode,
        Description = "The last administrator cannot be removed or demoted.",
    });

    private static string NewConcurrencyStamp() => Guid.NewGuid().ToString("N");

    private static Task<T> Get<T>(LeanCorpusUser user, CancellationToken cancellationToken, T value)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(user);
        return Task.FromResult(value);
    }

    private static Task Set(LeanCorpusUser user, CancellationToken cancellationToken, Action apply)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(user);
        apply();
        return Task.CompletedTask;
    }
}
