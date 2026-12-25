namespace Rowles.LeanCorpus.Server.Security.Storage;

/// <summary>An API key. Only the SHA-256 hash of the secret is stored.</summary>
internal sealed record StoredApiKey(
    string Id,
    string Name,
    string SecretHash,
    string Role,
    string CreatedBy,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ExpiresUtc,
    DateTimeOffset? RevokedUtc);
