using System.Net;
using System.Threading.RateLimiting;

namespace Rowles.LeanCorpus.Server.Security.Authentication;

/// <summary>
/// Bounds password sign-in attempts before any password is checked: a fixed window of attempts per client address,
/// whatever user names it tries, and a limit on password checks running at once across all clients.
/// </summary>
/// <remarks>
/// Identity lockout protects one account; this protects the server from guessing across many accounts and from the
/// hashing and audit work of a flood of attempts. Behind a proxy, configure forwarded headers so the client address is
/// the caller's, not the proxy's.
/// </remarks>
public sealed class SignInRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<IPAddress?> _limiter;

    /// <summary>Creates the limiter from the security options.</summary>
    public SignInRateLimiter(LeanCorpusSecurityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        PartitionedRateLimiter<IPAddress?> perClient = PartitionedRateLimiter.Create<IPAddress?, string>(address =>
            RateLimitPartition.GetFixedWindowLimiter(address?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = options.SignInAttemptsPerWindow,
                Window = options.SignInWindow,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
        PartitionedRateLimiter<IPAddress?> concurrent = PartitionedRateLimiter.Create<IPAddress?, string>(_ =>
            RateLimitPartition.GetConcurrencyLimiter("all", _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = options.MaximumConcurrentSignIns,
                QueueLimit = options.MaximumConcurrentSignIns * 4,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            }));
        _limiter = PartitionedRateLimiter.CreateChained(perClient, concurrent);
    }

    /// <summary>Admits one sign-in attempt from <paramref name="client"/>. Dispose the lease when the attempt finishes.</summary>
    /// <returns>A lease; when <see cref="RateLimitLease.IsAcquired"/> is false the attempt must be refused unchecked.</returns>
    public ValueTask<RateLimitLease> AcquireAsync(IPAddress? client, CancellationToken cancellationToken = default) =>
        _limiter.AcquireAsync(client, 1, cancellationToken);

    /// <inheritdoc />
    public void Dispose() => _limiter.Dispose();
}
