using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Rowles.LeanCorpus.Configuration;

/// <summary>Registers LeanCorpus index settings with Microsoft options.</summary>
public static class LeanCorpusOptionsServiceCollectionExtensions
{
    /// <summary>
    /// Binds named <see cref="LeanCorpusIndexOptions"/> from <paramref name="configuration"/>: its <c>Defaults</c>
    /// section first, then <c>Indices:{name}</c>. Registers <see cref="ILeanCorpusIndexOptionsCatalogue"/> to list and
    /// read the declared indexes. Call once.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The LeanCorpus section, usually <c>configuration.GetSection("LeanCorpus")</c>.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <remarks>
    /// <c>IOptionsMonitor&lt;LeanCorpusIndexOptions&gt;</c> reports reloads for indexes declared when this method runs.
    /// The catalogue always reads the current configuration.
    /// </remarks>
    public static IServiceCollection AddLeanCorpusOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions();
        var setup = new LeanCorpusIndexOptionsSetup(configuration);
        services.AddSingleton<IConfigureOptions<LeanCorpusIndexOptions>>(setup);
        services.AddSingleton<IValidateOptions<LeanCorpusIndexOptions>>(setup);
        services.AddSingleton<IOptionsChangeTokenSource<LeanCorpusIndexOptions>>(
            new ConfigurationChangeTokenSource<LeanCorpusIndexOptions>(Options.DefaultName, configuration));
        foreach (string name in setup.IndexNames)
        {
            services.AddSingleton<IOptionsChangeTokenSource<LeanCorpusIndexOptions>>(
                new ConfigurationChangeTokenSource<LeanCorpusIndexOptions>(name, configuration));
        }

        services.TryAddSingleton<ILeanCorpusIndexOptionsCatalogue>(provider =>
            new LeanCorpusIndexOptionsCatalogue(setup, provider.GetRequiredService<IOptionsFactory<LeanCorpusIndexOptions>>()));
        return services;
    }

    private sealed class LeanCorpusIndexOptionsCatalogue(LeanCorpusIndexOptionsSetup setup, IOptionsFactory<LeanCorpusIndexOptions> factory)
        : ILeanCorpusIndexOptionsCatalogue
    {
        public IReadOnlyList<string> IndexNames => setup.IndexNames;

        public LeanCorpusIndexOptions Get(string name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            return factory.Create(name);
        }
    }
}
