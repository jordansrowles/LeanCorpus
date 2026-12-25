namespace Rowles.LeanCorpus.Server.Security;

/// <summary>A local Server user, managed through ASP.NET Core Identity's <c>UserManager</c>.</summary>
/// <remarks>Instances are detached copies: changes take effect only through <c>UserManager</c>, which persists them
/// with an optimistic concurrency check.</remarks>
public sealed class LeanCorpusUser
{
    /// <summary>Gets or sets the immutable user id, <c>user:</c> followed by the lower-case user name. It is the audit subject.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the user name.</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>Gets or sets the user name normalised by Identity for lookups.</summary>
    public string? NormalizedUserName { get; set; }

    /// <summary>Gets or sets the Identity password hash.</summary>
    public string? PasswordHash { get; set; }

    /// <summary>Gets or sets the security stamp. Changing it ends the user's sessions.</summary>
    public string? SecurityStamp { get; set; }

    /// <summary>Gets or sets the stamp used for optimistic concurrency.</summary>
    public string ConcurrencyStamp { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets or sets the fixed role: Viewer, Operator or Administrator.</summary>
    public string Role { get; set; } = LeanCorpusRoles.Viewer;

    /// <summary>Gets or sets when the user was created.</summary>
    public DateTimeOffset CreatedUtc { get; set; }

    /// <summary>Gets or sets the consecutive failed sign-in count.</summary>
    public int AccessFailedCount { get; set; }

    /// <summary>Gets or sets whether the user can be locked out.</summary>
    public bool LockoutEnabled { get; set; }

    /// <summary>Gets or sets when a lockout ends, if locked out.</summary>
    public DateTimeOffset? LockoutEnd { get; set; }

    /// <summary>Creates the user id for a user name.</summary>
    public static string IdFor(string userName) => "user:" + userName.ToLowerInvariant();
}
