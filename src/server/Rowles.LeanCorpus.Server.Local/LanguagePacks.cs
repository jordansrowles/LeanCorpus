using Rowles.LeanCorpus.Chinese;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Japanese;
using Rowles.LeanCorpus.Korean;
using Rowles.LeanCorpus.SouthEastAsian;

namespace Rowles.LeanCorpus.Server.Local;

/// <summary>Registers every language pack with the host. Each one loads its data when an index first uses the language.</summary>
internal static class LanguagePacks
{
    internal static IServiceCollection AddLanguagePacks(this IServiceCollection services)
    {
        services
            .AddLeanCorpusLexicon(ChineseLexiconPack.LanguageCode, ChineseLexiconPack.Open, ChineseLexiconPack.Identity)
            .AddLeanCorpusLexicon(JapaneseLexiconPack.LanguageCode, JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity)
            .AddLeanCorpusLexicon(KoreanLexiconPack.LanguageCode, KoreanLexiconPack.Open, KoreanLexiconPack.Identity);
        foreach (string code in SouthEastAsianLexiconPack.LanguageCodes)
            services.AddLeanCorpusLexicon(code, () => SouthEastAsianLexiconPack.Open(code), SouthEastAsianLexiconPack.GetIdentity(code));
        return services;
    }
}
