using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Rowles.LeanCorpus.DependencyInjection.Internal;

namespace Rowles.LeanCorpus.DependencyInjection;

/// <summary>Registers LeanCorpus indexes with Microsoft dependency injection.</summary>
public static class LeanCorpusServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ILeanCorpusIndexProvider"/> and <see cref="ILeanCorpusIndexFactory"/> as one singleton that
    /// owns every index it opens and closes them when the service provider is disposed. Calling this again adds to the
    /// same set of indexes.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Registers named indexes. Optional when only the factory is used.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <remarks>
    /// Indexes are opened on first use, not at registration. Registrations made after the service provider is built
    /// are ignored.
    /// </remarks>
    public static IServiceCollection AddLeanCorpus(this IServiceCollection services, Action<LeanCorpusIndexCollection>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        LeanCorpusIndexCollection? indexes = null;
        foreach (ServiceDescriptor descriptor in services)
        {
            if (descriptor.ServiceType == typeof(LeanCorpusIndexCollection) && descriptor.ImplementationInstance is LeanCorpusIndexCollection existing)
            {
                indexes = existing;
                break;
            }
        }

        if (indexes is null)
        {
            indexes = new LeanCorpusIndexCollection();
            services.AddSingleton(indexes);
        }

        configure?.Invoke(indexes);
        services.TryAddSingleton(static provider => new LeanCorpusIndexRegistry(provider.GetRequiredService<LeanCorpusIndexCollection>()));
        services.TryAddSingleton<ILeanCorpusIndexProvider>(static provider => provider.GetRequiredService<LeanCorpusIndexRegistry>());
        services.TryAddSingleton<ILeanCorpusIndexFactory>(static provider => provider.GetRequiredService<LeanCorpusIndexRegistry>());
        return services;
    }
}
