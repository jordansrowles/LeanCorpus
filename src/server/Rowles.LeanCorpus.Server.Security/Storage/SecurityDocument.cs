using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Security.Storage;

/// <summary>The persisted security state. Secrets are stored only as hashes.</summary>
internal sealed record SecurityDocument(int Version, IReadOnlyList<StoredUser> Users, IReadOnlyList<StoredApiKey> ApiKeys)
{
    internal const int CurrentVersion = 2;

    internal static SecurityDocument Empty { get; } = new(CurrentVersion, [], []);
}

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

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(SecurityDocument))]
internal sealed partial class SecurityJsonContext : JsonSerializerContext;
