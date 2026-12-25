using Rowles.LeanCorpus.Server.AdminUI.Components.Workbench;
using Rowles.LeanCorpus.Server.AdminUI.Features.Tools;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.FluentUI.AspNetCore.Components;
using Rowles.LeanCorpus.Server.AdminUI.Features.Documents;
using Rowles.LeanCorpus.Server.AdminUI.Features.Indices;
using Rowles.LeanCorpus.Server.AdminUI.Features.Maintenance;
using Rowles.LeanCorpus.Server.AdminUI.Features.Search;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;

namespace Rowles.LeanCorpus.Server.AdminUI;

/// <summary>Registers the LeanCorpus Admin UI components.</summary>
public static class LeanCorpusAdminUIExtensions
{
    /// <summary>
    /// Adds the services behind the Admin UI components. The host supplies interactive server rendering, authentication,
    /// the authorisation policies named in <see cref="LeanCorpusAdminUIOptions"/>, the
    /// <c>Rowles.LeanCorpus.Server.Abstractions</c> services, and a page under <see cref="LeanCorpusAdminUIOptions.PathPrefix"/>
    /// that renders the <c>LeanCorpusAdmin</c> component. Every action goes through those services as the signed-in
    /// user, so the components can never do more than that user's own rights.
    /// </summary>
    public static IServiceCollection AddLeanCorpusAdminUI(this IServiceCollection services, Action<LeanCorpusAdminUIOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        LeanCorpusAdminUIOptions options = new();
        configure?.Invoke(options);
        if (options.NormalisedPrefix.Length == 0)
            throw new ArgumentException("The Admin UI path prefix must not be empty.", nameof(configure));
        if (options.MaximumImportBytes <= 0)
            throw new ArgumentException("The Admin UI import limit must be positive.", nameof(configure));

        services.TryAddSingleton(options);
        services.AddFluentUIComponents();
        services.TryAddScoped<LeanCorpusAdminAccess>();
        services.TryAddScoped<IndexCatalogue>();
        services.TryAddScoped<MaintenanceActions>();
        services.TryAddScoped<DocumentActions>();
        services.TryAddScoped<SearchActions>();
        services.TryAddScoped<WorkbenchActions>();
        services.TryAddScoped<IndexTools>();
        services.TryAddScoped<ServerTools>();
        services.AddAuthorization();
        services.AddCascadingAuthenticationState();
        services.PostConfigure<AuthorizationOptions>(authorisation =>
        {
            foreach (string policy in new[] { options.ViewPolicy, options.OperatePolicy, options.AdministerPolicy })
            {
                if (authorisation.GetPolicy(policy) is null)
                    authorisation.AddPolicy(policy, builder => builder.RequireAuthenticatedUser());
            }
        });
        return services;
    }
}
