namespace Rowles.LeanCorpus.Server.Security.Storage;

/// <summary>A local user, as persisted for the ASP.NET Core Identity user store.</summary>
internal sealed record StoredUser(
    string Id,
    string UserName,
    string NormalizedUserName,
    string? PasswordHash,
    string? SecurityStamp,
    string ConcurrencyStamp,
    string Role,
    DateTimeOffset CreatedUtc,
    int AccessFailedCount,
    bool LockoutEnabled,
    DateTimeOffset? LockoutEnd);
