using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security.Audit;

namespace Rowles.LeanCorpus.Server.Security.Hosting;

/// <summary>Runs first-start security: the bootstrap administrator or a single-use setup link, and the bound-address exposure check.</summary>
public sealed class SecurityBootstrapService(
    LeanCorpusSecurityService security,
    IServiceScopeFactory scopes,
    JsonlAuditPublisher audit,
    IServer server,
    IHostApplicationLifetime lifetime,
    ILogger<SecurityBootstrapService> logger,
    SecurityBootstrapOptions bootstrap) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        LeanCorpusSecurityOptions options = security.Options;
        if (!security.HasUsers && options.BootstrapUserName is { Length: > 0 } userName && options.BootstrapPasswordFile is { Length: > 0 } file)
        {
            string password = (await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false)).TrimEnd('\r', '\n');
            SecurityResult created;
            AsyncServiceScope scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
                created = await scope.ServiceProvider.GetRequiredService<LeanCorpusUserService>().CreateUserAsync(userName, password, LeanCorpusRoles.Administrator).ConfigureAwait(false);
            if (!created.Succeeded)
                throw new InvalidOperationException($"The bootstrap administrator could not be created: {created.Error}");
            logger.LogInformation("Created bootstrap administrator {UserName} from the configured password file.", userName);
            await audit.PublishSecurityEventAsync(OperationKind.ManageSecurity, new CallerIdentity("system", "bootstrap", [], true), true, null, $"created administrator {userName}", cancellationToken).ConfigureAwait(false);
        }

        lifetime.ApplicationStarted.Register(OnStarted);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void OnStarted()
    {
        string[] addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses.ToArray() ?? [];
        IReadOnlyList<string> insecure = ListenerExposureGuard.FindInsecureListeners(addresses);
        if (insecure.Count > 0 && !security.Options.AllowInsecureHttp)
        {
            logger.LogCritical(
                "LeanCorpus Server is bound to plain HTTP on non-loopback addresses ({Addresses}) without LeanCorpus:Security:AllowInsecureHttp. Stopping.",
                string.Join(", ", insecure));
            lifetime.StopApplication();
            return;
        }

        if (!security.HasUsers)
        {
            string? token = security.IssueSetupToken();
            string baseAddress = addresses.FirstOrDefault() ?? "http://127.0.0.1:5080";
            if (token is not null)
            {
                // The setup link is single-use, expires, and only creates the first administrator. It is not a password.
                logger.LogWarning(
                    "No LeanCorpus users exist. Open {SetupUrl} within {Minutes} minutes to create the first administrator.",
                    $"{baseAddress.TrimEnd('/')}{bootstrap.SetupPath}?token={token}",
                    (int)security.Options.SetupTokenLifetime.TotalMinutes);
            }
        }
    }
}

/// <summary>Where the host serves the first-run setup page.</summary>
/// <param name="SetupPath">Absolute path of the setup page, for example <c>/studio/setup</c>.</param>
public sealed record SecurityBootstrapOptions(string SetupPath);
