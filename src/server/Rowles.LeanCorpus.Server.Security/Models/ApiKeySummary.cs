namespace Rowles.LeanCorpus.Server.Security.Models;

/// <summary>An API key as shown to administrators. Never carries the secret.</summary>
public sealed record ApiKeySummary(string Id, string Name, string Role, string CreatedBy, DateTimeOffset CreatedUtc, DateTimeOffset? ExpiresUtc, DateTimeOffset? RevokedUtc)
{
    /// <summary>Gets whether the key can currently authenticate.</summary>
    public bool IsActive(DateTimeOffset now) => RevokedUtc is null && (ExpiresUtc is null || ExpiresUtc > now);
}
