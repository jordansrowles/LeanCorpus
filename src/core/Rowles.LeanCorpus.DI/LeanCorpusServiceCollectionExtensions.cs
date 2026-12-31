using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Rowles.LeanCorpus.Analysis.Analysers;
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
        LeanCorpusIndexCollection indexes = AddCollection(services);
        configure?.Invoke(indexes);
        return services;
    }

    /// <summary>Registers a language's lexicon, such as the data of a LeanCorpus language pack.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="languageCode">A BCP 47 language tag: zh, ja, ko, th, lo, my or km.</param>
    /// <param name="open">Opens the data. Called when the language is first used.</param>
    /// <param name="identity">The data's identity, such as a language pack's <c>Identity</c>.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="identity"/> is not valid.</exception>
    /// <exception cref="NotSupportedException">The language does not take a lexicon.</exception>
    /// <remarks>See <see cref="AddLeanCorpusLexicon(IServiceCollection, LanguageLexicon)"/>.</remarks>
    /// <example>
    /// <code>
    /// services.AddLeanCorpusLexicon(JapaneseLexiconPack.LanguageCode, JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity);
    /// </code>
    /// </example>
    public static IServiceCollection AddLeanCorpusLexicon(this IServiceCollection services, string languageCode, Func<Stream> open, string identity) =>
        services.AddLeanCorpusLexicon(LanguageLexicon.FromStream(languageCode, open, identity));

    /// <summary>Registers a language's lexicon, such as a dictionary file of your own.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="lexicon">The lexicon. Registering another one for the same language replaces it.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <remarks>
    /// The lexicon is registered with <see cref="AnalyserFactory"/> when <see cref="ILeanCorpusIndexProvider"/> or
    /// <see cref="ILeanCorpusIndexFactory"/> is first resolved, before any index opens. Its data loads when the language
    /// is first used. A language has one lexicon for the life of the process, so resolving them fails when another
    /// lexicon is already in use for the language.
    /// </remarks>
    public static IServiceCollection AddLeanCorpusLexicon(this IServiceCollection services, LanguageLexicon lexicon)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(lexicon);
        AddCollection(services).Lexicons[lexicon.LanguageCode] = lexicon;
        return services;
    }

    private static LeanCorpusIndexCollection AddCollection(IServiceCollection services)
    {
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

        services.TryAddSingleton(static provider => new LeanCorpusIndexRegistry(provider.GetRequiredService<LeanCorpusIndexCollection>()));
        services.TryAddSingleton<ILeanCorpusIndexProvider>(static provider => provider.GetRequiredService<LeanCorpusIndexRegistry>());
        services.TryAddSingleton<ILeanCorpusIndexFactory>(static provider => provider.GetRequiredService<LeanCorpusIndexRegistry>());
        return indexes;
    }
}
