namespace Rowles.LeanCorpus.Server.Security;

/// <summary>Configures Server-owned security. Bound from <c>LeanCorpus:Security</c> by the reference host.</summary>
public sealed class LeanCorpusSecurityOptions
{
    /// <summary>The configuration section used by the reference host.</summary>
    public const string SectionName = "LeanCorpus:Security";

    /// <summary>Gets or sets the directory holding the security store and audit log. Defaults to <c>system</c> below the data root.</summary>
    public string SystemRoot { get; set; } = string.Empty;

    /// <summary>Gets or sets whether plain HTTP listeners on non-loopback addresses are allowed, for example behind a TLS-terminating proxy.</summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>Gets or sets how long the first-run setup token remains valid.</summary>
    public TimeSpan SetupTokenLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Gets or sets the user name of an administrator created at first start from <see cref="BootstrapPasswordFile"/>.</summary>
    public string? BootstrapUserName { get; set; }

    /// <summary>Gets or sets a file holding the bootstrap administrator password, for containers and automation.</summary>
    public string? BootstrapPasswordFile { get; set; }

    /// <summary>Gets or sets the minimum password length.</summary>
    public int MinimumPasswordLength { get; set; } = 12;

    /// <summary>Gets or sets the number of consecutive failed sign-ins before a user is locked out.</summary>
    public int MaximumFailedSignIns { get; set; } = 5;

    /// <summary>Gets or sets how long a locked-out user stays locked.</summary>
    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets how many sign-in attempts one client address may make per <see cref="SignInWindow"/>, across all user names.</summary>
    public int SignInAttemptsPerWindow { get; set; } = 10;

    /// <summary>Gets or sets the window that <see cref="SignInAttemptsPerWindow"/> applies to.</summary>
    public TimeSpan SignInWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets how many password checks may run at once across all clients; a few more wait, the rest are refused.</summary>
    public int MaximumConcurrentSignIns { get; set; } = 4;

    /// <summary>Gets or sets the sign-in cookie lifetime.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>Gets or sets whether successful read operations (search, list, metadata, inspection) are audited. Writes, administration, security events and failures are always audited.</summary>
    public bool AuditReads { get; set; }

    /// <summary>Gets or sets the size at which the active audit file is rotated.</summary>
    public long MaximumAuditFileBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>Gets or sets how many audit records are kept for retry while the log cannot be written; older ones are dropped and counted.</summary>
    public int MaximumPendingAuditRecords { get; set; } = 100_000;

    /// <summary>Gets or sets the number of rotated audit files to keep.</summary>
    public int MaximumAuditFiles { get; set; } = 10;

    /// <summary>
    /// Gets or sets the number of rotated audit files to keep for callers who are not signed in. Their records, such as
    /// failed sign-ins, have files of their own, so that they cannot push out the records of signed-in users.
    /// </summary>
    public int MaximumUnauthenticatedAuditFiles { get; set; } = 2;

    /// <summary>Gets or sets how long audit records are kept. Older ones are removed within about an hour. Zero keeps them until the files rotate out.</summary>
    public TimeSpan AuditRetention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>Validates the options.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(SystemRoot))
            throw new InvalidOperationException("LeanCorpus security requires a system root directory.");
        if (MinimumPasswordLength < 8)
            throw new InvalidOperationException("The minimum password length must be at least 8.");
        if (MaximumFailedSignIns < 1)
            throw new InvalidOperationException("The maximum failed sign-in count must be positive.");
        if (SignInAttemptsPerWindow < 1 || MaximumConcurrentSignIns < 1 || SignInWindow <= TimeSpan.Zero)
            throw new InvalidOperationException("Sign-in rate limits must be positive.");
        if (SetupTokenLifetime <= TimeSpan.Zero || LockoutDuration <= TimeSpan.Zero || SessionLifetime <= TimeSpan.Zero)
            throw new InvalidOperationException("Security lifetimes must be positive.");
        if (MaximumAuditFileBytes < 4096 || MaximumAuditFiles < 1 || MaximumUnauthenticatedAuditFiles < 1 || MaximumPendingAuditRecords < 1)
            throw new InvalidOperationException("Audit rotation limits are too small.");
        if (AuditRetention < TimeSpan.Zero)
            throw new InvalidOperationException("The audit retention cannot be negative.");
        if (string.IsNullOrWhiteSpace(BootstrapUserName) != string.IsNullOrWhiteSpace(BootstrapPasswordFile))
            throw new InvalidOperationException("BootstrapUserName and BootstrapPasswordFile must be set together.");
    }
}
