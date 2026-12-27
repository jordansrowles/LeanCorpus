using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.AspNetCore.Authentication;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Authentication;
using Rowles.LeanCorpus.Server.Security.Authorisation;
using Rowles.LeanCorpus.Server.Security.Hosting;
using Rowles.LeanCorpus.Server.Security.Storage;

namespace Rowles.LeanCorpus.Server.Security.DependencyInjection;

/// <summary>Registers Server-owned security for a LeanCorpus Server host.</summary>
public static class LeanCorpusSecurityServiceCollectionExtensions
{
    /// <summary>Authorisation policy: any signed-in role.</summary>
    public const string ViewerPolicy = "LeanCorpus.Viewer";

    /// <summary>Authorisation policy: Operator or Administrator.</summary>
    public const string OperatorPolicy = "LeanCorpus.Operator";

    /// <summary>Authorisation policy: Administrator.</summary>
    public const string AdministratorPolicy = "LeanCorpus.Administrator";

    /// <summary>
    /// Registers ASP.NET Core Identity for local users, API keys, fixed roles, the JSONL audit log and the
    /// authentication schemes, and replaces the anonymous Community authentication, authorisation and audit ports.
    /// Call after <c>AddLeanCorpusServerCore</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="dataRoot">The server data root; security state lives in its <c>system</c> directory by default.</param>
    /// <param name="configure">Optional configuration.</param>
    /// <param name="studioBasePath">Base path of the Studio pages that host sign-in and setup.</param>
    public static IServiceCollection AddLeanCorpusServerSecurity(
        this IServiceCollection services,
        string dataRoot,
        Action<LeanCorpusSecurityOptions>? configure = null,
        string studioBasePath = "/studio")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection.LeanCorpusServerServiceCollectionExtensions
            .AddLeanCorpusServerTelemetryMeter(services, Diagnostics.SecurityTelemetryIdentity.MeterName);
        LeanCorpusSecurityOptions options = new() { SystemRoot = Path.Combine(Path.GetFullPath(dataRoot), "system") };
        configure?.Invoke(options);
        options.Validate();
        string basePath = "/" + studioBasePath.Trim('/');

        services.AddSingleton(options);
        services.AddSingleton<LeanCorpusSecurityService>();
        services.AddScoped<LeanCorpusUserService>();
        services.AddSingleton<SignInRateLimiter>();
        services.AddSingleton<JsonlAuditPublisher>();
        services.AddSingleton<AuditLogReader>();
        services.AddSingleton(new SecurityBootstrapOptions(basePath + "/setup"));
        services.AddHttpContextAccessor();

        // Registered after the Community defaults so that these resolve; ServerPortSet reads the last registration.
        services.AddSingleton<IAuditPublisher>(provider => provider.GetRequiredService<JsonlAuditPublisher>());
        services.AddSingleton<IAuthorisationService, RoleAuthorisationService>();
        services.AddSingleton<IAuthenticationProvider, AspNetCoreAuthenticationProvider>();
        services.AddHostedService(provider => provider.GetRequiredService<JsonlAuditPublisher>());
        services.AddHostedService<SecurityBootstrapService>();

        services.AddDataProtection()
            .SetApplicationName("LeanCorpus.Server")
            .PersistKeysToFileSystem(CreateOwnerOnlyDirectory(Path.Combine(options.SystemRoot, "keys")));

        // Local users are ASP.NET Core Identity users: Identity hashes passwords, applies the password policy and
        // lockout, and issues and validates the security stamp that ends sessions after a password or role change.
        services.AddIdentityCore<LeanCorpusUser>(identity =>
            {
                identity.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@";
                identity.User.RequireUniqueEmail = false;
                identity.Password.RequiredLength = options.MinimumPasswordLength;
                identity.Password.RequiredUniqueChars = 1;
                identity.Password.RequireDigit = false;
                identity.Password.RequireLowercase = false;
                identity.Password.RequireUppercase = false;
                identity.Password.RequireNonAlphanumeric = false;
                identity.Lockout.AllowedForNewUsers = true;
                identity.Lockout.MaxFailedAccessAttempts = options.MaximumFailedSignIns;
                identity.Lockout.DefaultLockoutTimeSpan = options.LockoutDuration;
                identity.SignIn.RequireConfirmedAccount = false;
            })
            .AddUserStore<LeanCorpusUserStore>()
            .AddClaimsPrincipalFactory<LeanCorpusUserClaimsPrincipalFactory>()
            .AddSignInManager()
            .AddTokenProvider<DataProtectorTokenProvider<LeanCorpusUser>>(TokenOptions.DefaultProvider);
        // Check the security stamp on every request so that a password or role change ends sessions at once.
        // The store is in memory, so the check is a lookup, not I/O.
        services.Configure<SecurityStampValidatorOptions>(stamp => stamp.ValidationInterval = TimeSpan.Zero);

        services.AddAuthentication(LeanCorpusAuthenticationDefaults.Scheme)
            .AddPolicyScheme(LeanCorpusAuthenticationDefaults.Scheme, "LeanCorpus", policy =>
                policy.ForwardDefaultSelector = context =>
                    context.Request.Headers.Authorization.FirstOrDefault()?.StartsWith(LeanCorpusAuthenticationDefaults.ApiKeyAuthorizationPrefix, StringComparison.OrdinalIgnoreCase) == true
                        ? LeanCorpusAuthenticationDefaults.ApiKeyScheme
                        : LeanCorpusAuthenticationDefaults.CookieScheme)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(LeanCorpusAuthenticationDefaults.ApiKeyScheme, null)
            // Identity's own cookie schemes; its application cookie validates the security stamp on each request.
            .AddIdentityCookies(cookies => cookies.ApplicationCookie!.Configure(cookie =>
            {
                cookie.Cookie.Name = "LeanCorpus.Session";
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SameSite = SameSiteMode.Strict;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                cookie.Cookie.Path = "/";
                cookie.ExpireTimeSpan = options.SessionLifetime;
                cookie.SlidingExpiration = true;
                cookie.LoginPath = basePath + "/sign-in";
                cookie.LogoutPath = basePath + "/sign-out";
                cookie.AccessDeniedPath = basePath + "/denied";
                cookie.Events.OnRedirectToLogin = context => RedirectOrStatus(context, StatusCodes.Status401Unauthorized);
                cookie.Events.OnRedirectToAccessDenied = context => RedirectOrStatus(context, StatusCodes.Status403Forbidden);
            }));

        services.AddAuthorizationBuilder()
            .AddPolicy(ViewerPolicy, policy => policy.RequireRole(LeanCorpusRoles.Viewer, LeanCorpusRoles.Operator, LeanCorpusRoles.Administrator))
            .AddPolicy(OperatorPolicy, policy => policy.RequireRole(LeanCorpusRoles.Operator, LeanCorpusRoles.Administrator))
            .AddPolicy(AdministratorPolicy, policy => policy.RequireRole(LeanCorpusRoles.Administrator));
        return services;
    }

    /// <summary>Adds authentication and authorisation middleware. Call before mapping endpoints.</summary>
    public static IApplicationBuilder UseLeanCorpusServerSecurity(this IApplicationBuilder application)
    {
        ArgumentNullException.ThrowIfNull(application);
        application.UseAuthentication();
        application.UseMiddleware<Hosting.CrossOriginSessionGuard>();
        application.UseAuthorization();
        return application;
    }

    private static Task RedirectOrStatus(RedirectContext<CookieAuthenticationOptions> context, int status)
    {
        // API callers get a status code; browsers on Studio pages get redirected to sign-in.
        HttpRequest request = context.Request;
        bool isApi = request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase)
            || request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;
        if (isApi)
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }

    private static DirectoryInfo CreateOwnerOnlyDirectory(string path) => Storage.PrivateDirectory.Ensure(path, Path.GetDirectoryName(path));
}
