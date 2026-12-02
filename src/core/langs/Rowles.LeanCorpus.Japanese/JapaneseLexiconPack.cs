using Rowles.LeanCorpus.Languages;

namespace Rowles.LeanCorpus.Japanese;

/// <summary>
/// Japanese lexicon data: NAIST-jdic 0.6.3b-20111013 (BSD-3), compiled into a lattice codec for
/// <c>ja</c> morphological analysis.
/// </summary>
/// <remarks>
/// This package holds data only and references neither LeanCorpus nor Rowles.Text. Register it
/// once, before creating analysers, with whichever of the two the application uses:
/// <code>
/// AnalyserFactory.UseLexicon(JapaneseLexiconPack.LanguageCode, JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity);
/// </code>
/// To use UniDic instead, compile a local copy with <c>MeCabDictionaryCompiler</c> and register
/// the file with <c>LanguageLexicon.FromFile</c>.
/// </remarks>
public static class JapaneseLexiconPack
{
    /// <summary>The language this pack serves.</summary>
    public const string LanguageCode = "ja";

    /// <summary>The lexicon's identity, as the compiler recorded it in the codec.</summary>
    public static string Identity { get; } = "mecab-naist-jdic/0.6.3b-20111013+sha256:11bbabef26884a4a";

    /// <summary>Opens the codec. The caller owns the stream.</summary>
    /// <returns>A stream over the embedded codec, read in place.</returns>
    /// <exception cref="InvalidOperationException">Thrown when this build of the pack has no data.</exception>
    public static Stream Open() => LexiconPackResource.Open(typeof(JapaneseLexiconPack).Assembly, "ja.jlc");
}
