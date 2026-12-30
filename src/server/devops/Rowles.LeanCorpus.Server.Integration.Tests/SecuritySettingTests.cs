using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Authentication;
using Rowles.LeanCorpus.Server.Security.Hosting;
using Rowles.LeanCorpus.Server.Security.Models;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

/// <summary>Changes one security setting at a time and checks something it should change, on both sides of the limit.</summary>
[Area(TestArea.Server)]
public sealed class SecuritySettingTests
{
    private const string Password = "administrator password";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    #region Accounts

    [Theory]
    [InlineData(null, 12)]
    [InlineData(8, 8)]
    [InlineData(20, 20)]
    public async Task MinimumPasswordLength_AppliesToNewAndChangedPasswords(int? setting, int shortest)
    {
        await using ServerHostScope host = await StartAsync(options => options.MinimumPasswordLength = setting ?? options.MinimumPasswordLength);
        Assert.False((await host.WithUsersAsync(users => users.CreateUserAsync("asha", new string('p', shortest - 1), LeanCorpusRoles.Viewer))).Succeeded);
        Assert.True((await host.WithUsersAsync(users => users.CreateUserAsync("asha", new string('p', shortest), LeanCorpusRoles.Viewer))).Succeeded);
        Assert.False((await host.WithUsersAsync(users => users.SetPasswordAsync("asha", new string('q', shortest - 1)))).Succeeded);
        Assert.True((await host.WithUsersAsync(users => users.SetPasswordAsync("asha", new string('q', shortest)))).Succeeded);
    }

    [Fact]
    public async Task LockoutDuration_SetsHowLongAUserIsLockedOut()
    {
        await using ServerHostScope host = await StartAsync(static options =>
        {
            options.MaximumFailedSignIns = 2;
            options.LockoutDuration = TimeSpan.FromHours(7);
        });
        await host.CreateUserAsync("rhys", Password, LeanCorpusRoles.Viewer);
        Assert.False((await host.WithUsersAsync(static users => users.PasswordSignInAsync("rhys", "wrong"))).IsLockedOut);
        DateTimeOffset before = DateTimeOffset.UtcNow;
        Assert.True((await host.WithUsersAsync(static users => users.PasswordSignInAsync("rhys", "wrong"))).IsLockedOut);
        DateTimeOffset after = DateTimeOffset.UtcNow;

        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        UserManager<LeanCorpusUser> manager = scope.ServiceProvider.GetRequiredService<UserManager<LeanCorpusUser>>();
        DateTimeOffset? end = await manager.GetLockoutEndDateAsync((await manager.FindByNameAsync("rhys"))!);
        Assert.InRange(end!.Value, before.AddHours(7), after.AddHours(7));
        Assert.True((await host.WithUsersAsync(static users => users.PasswordSignInAsync("rhys", Password))).IsLockedOut);
    }

    [Fact]
    public async Task SessionLifetime_SetsWhenASignInEnds()
    {
        await using ServerHostScope host = await StartAsync(static options => options.SessionLifetime = TimeSpan.FromMinutes(95));
        await host.CreateUserAsync("asha", Password, LeanCorpusRoles.Viewer);
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        DefaultHttpContext context = new() { RequestServices = scope.ServiceProvider };
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = context;

        Assert.True((await scope.ServiceProvider.GetRequiredService<LeanCorpusUserService>().PasswordSignInAsync("asha", Password)).Succeeded);

        string cookie = Assert.Single(context.Response.Headers.SetCookie, static value => value!.StartsWith("LeanCorpus.Session=", StringComparison.Ordinal))!;
        CookieAuthenticationOptions options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        AuthenticationTicket ticket = options.TicketDataFormat.Unprotect(Uri.UnescapeDataString(cookie["LeanCorpus.Session=".Length..cookie.IndexOf(';', StringComparison.Ordinal)]))!;
        Assert.Equal("asha", ticket.Principal.FindFirstValue(ClaimTypes.Name));
        Assert.Equal(TimeSpan.FromMinutes(95), ticket.Properties.ExpiresUtc - ticket.Properties.IssuedUtc);
    }

    #endregion

    #region Attempts to sign in

    [Fact]
    public async Task SignInWindow_SetsWhenAClientMayTryAgain()
    {
        using SignInRateLimiter limiter = new(new LeanCorpusSecurityOptions { SignInAttemptsPerWindow = 1, SignInWindow = TimeSpan.FromHours(3) });
        using RateLimitLease first = await limiter.AcquireAsync(IPAddress.Loopback, Ct);
        using RateLimitLease second = await limiter.AcquireAsync(IPAddress.Loopback, Ct);
        using RateLimitLease other = await limiter.AcquireAsync(IPAddress.IPv6Loopback, Ct);

        Assert.Equal((true, false, true), (first.IsAcquired, second.IsAcquired, other.IsAcquired));
        Assert.True(second.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan wait));
        Assert.InRange(wait, TimeSpan.FromHours(2.5), TimeSpan.FromHours(3));
    }

    [Fact]
    public async Task MaximumConcurrentSignIns_HoldsUpAFewAndRefusesTheRest()
    {
        using SignInRateLimiter limiter = new(new LeanCorpusSecurityOptions { SignInAttemptsPerWindow = 1000, MaximumConcurrentSignIns = 2 });
        RateLimitLease first = await limiter.AcquireAsync(IPAddress.Loopback, Ct);
        using RateLimitLease second = await limiter.AcquireAsync(IPAddress.IPv6Loopback, Ct);
        Assert.True(first.IsAcquired && second.IsAcquired);

        // Four times as many may wait.
        Task<RateLimitLease>[] waiting = [.. Enumerable.Range(0, 8).Select(i => limiter.AcquireAsync(new IPAddress(i + 1), Ct).AsTask())];
        Assert.All(waiting, static attempt => Assert.False(attempt.IsCompleted));
        using (RateLimitLease refused = await limiter.AcquireAsync(IPAddress.Loopback, Ct))
            Assert.False(refused.IsAcquired);

        first.Dispose();
        foreach (Task<RateLimitLease> attempt in waiting)
        {
            using RateLimitLease lease = await attempt.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.True(lease.IsAcquired);
        }
    }

    #endregion

    #region First start

    [Fact]
    public async Task SetupTokenLifetime_SetsHowLongTheSetupLinkWorks()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "setup-token-");
        try
        {
            StoppedClock clock = new();
            LeanCorpusSecurityService security = new(new LeanCorpusSecurityOptions { SystemRoot = root, SetupTokenLifetime = TimeSpan.FromMinutes(20) }, clock);
            string token = security.IssueSetupToken()!;
            clock.Now += TimeSpan.FromMinutes(20) - TimeSpan.FromSeconds(1);
            Assert.True(security.IsSetupPending);
            Assert.True((await security.CompleteSetupAsync(token, static () => Task.FromResult(SecurityResult.Ok))).Succeeded);

            token = security.IssueSetupToken()!;
            clock.Now += TimeSpan.FromMinutes(20);
            Assert.False(security.IsSetupPending);
            Assert.False((await security.CompleteSetupAsync(token, static () => Task.FromResult(SecurityResult.Ok))).Succeeded);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BootstrapUser_IsCreatedOnceFromItsPasswordFile()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "bootstrap-");
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "password.txt");
        try
        {
            await File.WriteAllTextAsync(file, "too short\n", Ct);
            InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync("owner"));
            Assert.Contains("bootstrap administrator", refused.Message, StringComparison.Ordinal);

            // An editor ends the file with a new line, which is not part of the password.
            await File.WriteAllTextAsync(file, Password + "\r\n", Ct);
            await using (ServerHostScope host = await StartAsync("owner"))
            {
                SecurityUserSummary user = Assert.Single(host.Security.ListUsers());
                Assert.Equal(("owner", LeanCorpusRoles.Administrator), (user.UserName, user.Role));
                Assert.False(host.Security.IsSetupPending);
                await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
                UserManager<LeanCorpusUser> manager = scope.ServiceProvider.GetRequiredService<UserManager<LeanCorpusUser>>();
                Assert.True(await manager.CheckPasswordAsync((await manager.FindByNameAsync("owner"))!, Password));
            }

            await using ServerHostScope again = await StartAsync("another");
            Assert.Equal("owner", Assert.Single(again.Security.ListUsers()).UserName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        async Task<ServerHostScope> StartAsync(string userName) => await ServerHostScope.StartAsync(HttpProtocols.Http1, root, deleteRoot: false, secured: true, configureSecurity: options =>
        {
            options.BootstrapUserName = userName;
            options.BootstrapPasswordFile = file;
        });
    }

    [Theory]
    [InlineData("http://0.0.0.0:5080", false, true)]
    [InlineData("http://0.0.0.0:5080", true, false)]
    [InlineData("http://127.0.0.1:5080", false, false)]
    public async Task AllowInsecureHttp_KeepsAServerRunningThatOthersCanReachWithoutEncryption(string address, bool allowed, bool stops)
    {
        await using ServerHostScope host = await StartAsync(options => options.AllowInsecureHttp = allowed);
        using ListeningServer server = new(address);
        using Lifetime lifetime = new();
        SecurityBootstrapService bootstrap = new(
            new LeanCorpusSecurityService(host.Security.Options),
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            host.Services.GetRequiredService<JsonlAuditPublisher>(),
            server,
            lifetime,
            NullLogger<SecurityBootstrapService>.Instance,
            new SecurityBootstrapOptions("/studio/setup"));

        await bootstrap.StartAsync(Ct);
        Assert.False(lifetime.IsStopped);
        lifetime.Start();

        Assert.Equal(stops, lifetime.IsStopped);
        Assert.Equal(!stops, Record.Exception(() => ListenerExposureGuard.Validate([address], allowed)) is null);
    }

    #endregion

    #region Audit log

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuditReads_AddsSuccessfulReadsAndNothingElse(bool auditReads)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-reads-");
        try
        {
            LeanCorpusSecurityOptions options = new() { SystemRoot = root, AuditReads = auditReads };
            OperationKind[] operations = Enum.GetValues<OperationKind>();
            await using (JsonlAuditPublisher publisher = new(options))
            {
                foreach (OperationKind operation in operations)
                {
                    foreach (bool succeeded in new[] { true, false })
                        await publisher.PublishAsync(new AuditEvent(new OperationContext("request", operation, CallerIdentity.Anonymous, DateTimeOffset.UtcNow), succeeded, succeeded ? null : "refused"), Ct);
                }
            }

            IReadOnlyList<AuditRecord> records = new AuditLogReader(options).ReadRecent(1000);
            Assert.Equal(operations.Select(static operation => operation.ToString()).Order(),
                records.Where(static record => !record.Succeeded).Select(static record => record.Operation).Order());
            Assert.Equal(operations.Where(operation => auditReads || !Reads(operation)).Select(static operation => operation.ToString()).Order(),
                records.Where(static record => record.Succeeded).Select(static record => record.Operation).Order());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        static bool Reads(OperationKind operation) => operation.ToString().StartsWith("Read", StringComparison.Ordinal)
            || operation is OperationKind.ListIndexes or OperationKind.Search or OperationKind.Scan or OperationKind.Inspect;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task MaximumAuditFiles_SetsHowManyFullFilesAreKept(int maximum)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-files-");
        try
        {
            LeanCorpusSecurityOptions options = new() { SystemRoot = root, MaximumAuditFileBytes = 4096, MaximumAuditFiles = maximum };
            CallerIdentity administrator = new("user:asha", null, [LeanCorpusRoles.Administrator], true);
            await using (JsonlAuditPublisher publisher = new(options))
            {
                for (int i = 0; i < 400; i++)
                    await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, administrator, true, null, $"change {i}", Ct);
            }

            // The file in use comes on top.
            Assert.Equal(maximum + 1, Directory.GetFiles(root, "audit*.jsonl", SearchOption.AllDirectories).Length);
            Assert.Equal("change 399", new AuditLogReader(options).ReadRecent(1)[0].Detail);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task ACorrectedClock_NeitherLosesNorReordersAuditRecords(int secondsPerRecord)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-clock-");
        try
        {
            StoppedClock clock = new();
            LeanCorpusSecurityOptions options = new() { SystemRoot = root, MaximumAuditFileBytes = 4096, MaximumAuditFiles = 3, AuditRetention = TimeSpan.Zero };
            CallerIdentity administrator = new("user:asha", null, [LeanCorpusRoles.Administrator], true);
            await using JsonlAuditPublisher publisher = new(options, time: clock);
            for (int i = 0; i < 200; i++)
            {
                await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, administrator, true, null, $"change {i}", Ct);
                clock.Now += TimeSpan.FromSeconds(secondsPerRecord);
            }

            Assert.Equal(0, publisher.Status.LostRecords);
            string?[] kept = [.. new AuditLogReader(options).ReadRecent(200).Select(static record => record.Detail)];
            Assert.InRange(kept.Length, 20, 199);
            Assert.Equal(Enumerable.Range(0, kept.Length).Select(static i => $"change {199 - i}"), kept);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    #endregion

    private static ValueTask<ServerHostScope> StartAsync(Action<LeanCorpusSecurityOptions> configure)
        => ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true, configureSecurity: configure);

    private sealed class StoppedClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ListeningServer : IServer, IServerAddressesFeature
    {
        internal ListeningServer(string address)
        {
            Addresses = [address];
            Features.Set<IServerAddressesFeature>(this);
        }

        public ICollection<string> Addresses { get; }
        public bool PreferHostingUrls { get; set; }
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();

        internal bool IsStopped => _stopping.IsCancellationRequested;
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopping.Token;
        internal void Start() => _started.Cancel();
        public void StopApplication() => _stopping.Cancel();

        public void Dispose()
        {
            _started.Dispose();
            _stopping.Dispose();
        }
    }
}
