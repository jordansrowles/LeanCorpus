using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;

/// <summary>Registers the Admin UI's services over indexes registered with <c>AddLeanCorpus</c>.</summary>
public static class LeanCorpusIndexAdminServiceCollectionExtensions
{
    /// <summary>
    /// Registers index, inspection, health, maintenance, search and document services over the indexes that
    /// <see cref="LeanCorpusServiceCollectionExtensions.AddLeanCorpus"/> registered, so the Admin UI can run without an
    /// embedded server. The indexes are defined in code, so creating, deleting and writing are refused.
    /// </summary>
    /// <remarks>
    /// The services do not authorise callers: the Admin UI's policies guard its pages. Do not expose these services
    /// through another transport without your own authorisation.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures how documents are identified and queries are read.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddLeanCorpusIndexAdmin(this IServiceCollection services, Action<LeanCorpusIndexAdminOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        LeanCorpusIndexAdminOptions options = new();
        configure?.Invoke(options);
        LeanCorpusIndexAdminServices.Validate(options);

        services.AddSingleton(provider => new LeanCorpusIndexAdminServices(provider.GetRequiredService<ILeanCorpusIndexProvider>(), options, TimeProvider.System, provider.GetService<ILogger<LeanCorpusIndexAdminServices>>()));
        services.AddSingleton<IIndexService>(static provider => provider.GetRequiredService<LeanCorpusIndexAdminServices>());
        services.AddSingleton<IInspectionService>(static provider => provider.GetRequiredService<LeanCorpusIndexAdminServices>());
        services.AddSingleton<IHealthService>(static provider => provider.GetRequiredService<LeanCorpusIndexAdminServices>());
        services.AddSingleton<IIndexMaintenanceService>(static provider => provider.GetRequiredService<LeanCorpusIndexAdminServices>());
        services.AddSingleton<ISearchService>(static provider => provider.GetRequiredService<LeanCorpusIndexAdminServices>());
        services.AddSingleton<IDocumentService>(static provider => provider.GetRequiredService<LeanCorpusIndexAdminServices>());
        services.AddSingleton<IServiceFeatures, LeanCorpusIndexAdminFeatures>();
        return services;
    }
}
