using System.Security.Cryptography;
using System.Text;
using Rowles.LeanCorpus.Server.Security.Storage;

namespace Rowles.LeanCorpus.Server.Security;

/// <summary>A user as shown to administrators. Never carries secrets.</summary>
public sealed record SecurityUserSummary(string UserName, string Role, DateTimeOffset CreatedUtc, bool IsLockedOut);

/// <summary>An API key as shown to administrators. Never carries the secret.</summary>
public sealed record ApiKeySummary(string Id, string Name, string Role, string CreatedBy, DateTimeOffset CreatedUtc, DateTimeOffset? ExpiresUtc, DateTimeOffset? RevokedUtc)
{
    /// <summary>Gets whether the key can currently authenticate.</summary>
    public bool IsActive(DateTimeOffset now) => RevokedUtc is null && (ExpiresUtc is null || ExpiresUtc > now);
}

/// <summary>A newly created API key. <see cref="Key"/> is shown once and never stored.</summary>
public sealed record CreatedApiKey(ApiKeySummary Summary, string Key);

/// <summary>The outcome of a security operation.</summary>
public sealed record SecurityResult(bool Succeeded, string? Error = null)
{
    internal static SecurityResult Ok { get; } = new(true);

    internal static SecurityResult Fail(string error) => new(false, error);
}

/// <summary>A verified API key.</summary>
public sealed record VerifiedPrincipal(string SubjectId, string DisplayName, string Role);

/// <summary>
/// Owns the security store, API keys and the first-run setup token. Local users are managed through ASP.NET Core
/// Identity by <see cref="LeanCorpusUserService"/>.
/// </summary>
public sealed class LeanCorpusSecurityService
{
    internal const string ApiKeyPrefix = "lcs";
    private readonly LeanCorpusSecurityOptions _options;
    private readonly TimeProvider _time;
    private readonly Lock _tokenGate = new();
    private readonly SemaphoreSlim _setupGate = new(1, 1);
    private byte[]? _setupTokenHash;
    private DateTimeOffset _setupTokenExpiresUtc;

    /// <summary>Creates the service over the store in <see cref="LeanCorpusSecurityOptions.SystemRoot"/>.</summary>
    public LeanCorpusSecurityService(LeanCorpusSecurityOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _time = time ?? TimeProvider.System;
        Store = new SecurityStore(options.SystemRoot);
    }

    /// <summary>Gets the options in effect.</summary>
    public LeanCorpusSecurityOptions Options => _options;

    /// <summary>Gets whether any user exists. Without users the server needs first-run setup.</summary>
    public bool HasUsers => Store.Current.Users.Count > 0;

    /// <summary>Gets the path of the security store file.</summary>
    public string StorePath => Store.FilePath;

    internal SecurityStore Store { get; }

    /// <summary>Lists users.</summary>
    public IReadOnlyList<SecurityUserSummary> ListUsers()
    {
        DateTimeOffset now = _time.GetUtcNow();
        return Store.Current.Users
            .OrderBy(static user => user.UserName, StringComparer.OrdinalIgnoreCase)
            .Select(user => new SecurityUserSummary(user.UserName, user.Role, user.CreatedUtc, user.LockoutEnd > now))
            .ToArray();
    }

    /// <summary>Lists API keys, including revoked and expired ones.</summary>
    public IReadOnlyList<ApiKeySummary> ListApiKeys() => Store.Current.ApiKeys
        .OrderByDescending(static key => key.CreatedUtc)
        .Select(ToSummary)
        .ToArray();

    /// <summary>Creates an API key. The returned <see cref="CreatedApiKey.Key"/> is the only copy of the secret.</summary>
    public (CreatedApiKey? Key, string? Error) CreateApiKey(string name, string role, string createdBy, DateTimeOffset? expiresUtc = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
            return (null, "API key names are 1 to 100 characters.");
        if (LeanCorpusRoles.Normalise(role) is not { } canonicalRole)
            return (null, "The role is not recognised.");
        DateTimeOffset now = _time.GetUtcNow();
        if (expiresUtc is { } expiry && expiry <= now)
            return (null, "The expiry must be in the future.");
        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        string secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        StoredApiKey stored = new(id, name.Trim(), HashSecret(secret), canonicalRole, createdBy, now, expiresUtc, null);
        Store.Update(document => (document with { ApiKeys = [.. document.ApiKeys, stored] }, true));
        return (new CreatedApiKey(ToSummary(stored), $"{ApiKeyPrefix}_{id}_{secret}"), null);
    }

    /// <summary>Revokes an API key. Revocation takes effect on the next request.</summary>
    public SecurityResult RevokeApiKey(string id) => Store.Update(document =>
    {
        StoredApiKey? key = document.ApiKeys.FirstOrDefault(existing => string.Equals(existing.Id, id, StringComparison.Ordinal));
        if (key is null)
            return (document, SecurityResult.Fail("The API key does not exist."));
        if (key.RevokedUtc is not null)
            return (document, SecurityResult.Ok);
        StoredApiKey revoked = key with { RevokedUtc = _time.GetUtcNow() };
        return (document with { ApiKeys = document.ApiKeys.Select(existing => ReferenceEquals(existing, key) ? revoked : existing).ToArray() }, SecurityResult.Ok);
    });

    /// <summary>Verifies a presented API key.</summary>
    public VerifiedPrincipal? VerifyApiKey(string presented)
    {
        if (!TryParseApiKey(presented, out string id, out string secret))
            return null;
        StoredApiKey? key = Store.Current.ApiKeys.FirstOrDefault(existing => string.Equals(existing.Id, id, StringComparison.Ordinal));
        byte[] presentedHash = Convert.FromHexString(HashSecret(secret));
        byte[] storedHash = key is null ? new byte[presentedHash.Length] : Convert.FromHexString(key.SecretHash);
        bool matches = CryptographicOperations.FixedTimeEquals(presentedHash, storedHash);
        if (key is null || !matches || !ToSummary(key).IsActive(_time.GetUtcNow()))
            return null;
        return new VerifiedPrincipal("apikey:" + key.Id, key.Name, key.Role);
    }

    /// <summary>Creates a single-use first-run setup token when no users exist.</summary>
    /// <returns>The token, or <see langword="null"/> when users already exist.</returns>
    public string? IssueSetupToken()
    {
        if (HasUsers)
            return null;
        string token = Base64Url(RandomNumberGenerator.GetBytes(32));
        lock (_tokenGate)
        {
            _setupTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            _setupTokenExpiresUtc = _time.GetUtcNow() + _options.SetupTokenLifetime;
        }
        return token;
    }

    /// <summary>Gets whether a setup token is outstanding and unexpired.</summary>
    public bool IsSetupPending
    {
        get
        {
            lock (_tokenGate)
                return _setupTokenHash is not null && _time.GetUtcNow() < _setupTokenExpiresUtc && !HasUsers;
        }
    }

    /// <summary>Checks the setup token and, one caller at a time, runs <paramref name="createAdministrator"/>; the token is consumed when it succeeds.</summary>
    internal async Task<SecurityResult> CompleteSetupAsync(string token, Func<Task<SecurityResult>> createAdministrator)
    {
        await _setupGate.WaitAsync().ConfigureAwait(false);
        try
        {
            byte[]? expected;
            lock (_tokenGate)
                expected = _setupTokenHash is not null && _time.GetUtcNow() < _setupTokenExpiresUtc && !HasUsers ? _setupTokenHash : null;
            if (expected is null)
                return SecurityResult.Fail("Setup is not available. Restart the server to issue a new setup link.");
            byte[] presented = SHA256.HashData(Encoding.UTF8.GetBytes(token ?? string.Empty));
            if (!CryptographicOperations.FixedTimeEquals(presented, expected))
                return SecurityResult.Fail("The setup link is not valid.");
            SecurityResult created = await createAdministrator().ConfigureAwait(false);
            if (created.Succeeded)
            {
                lock (_tokenGate)
                    _setupTokenHash = null;
            }
            return created;
        }
        finally
        {
            _setupGate.Release();
        }
    }

    internal static bool TryParseApiKey(string? presented, out string id, out string secret)
    {
        id = string.Empty;
        secret = string.Empty;
        if (string.IsNullOrEmpty(presented) || presented.Length > 128)
            return false;
        string[] parts = presented.Split('_', 3);
        if (parts.Length != 3 || parts[0] != ApiKeyPrefix || parts[1].Length != 12 || parts[2].Length < 32)
            return false;
        id = parts[1];
        secret = parts[2];
        return true;
    }

    private static ApiKeySummary ToSummary(StoredApiKey key) =>
        new(key.Id, key.Name, key.Role, key.CreatedBy, key.CreatedUtc, key.ExpiresUtc, key.RevokedUtc);

    private static string HashSecret(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
