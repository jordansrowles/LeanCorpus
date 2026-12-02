using Rowles.LeanCorpus.Languages;

namespace Rowles.LeanCorpus.Korean;

/// <summary>
/// Korean lexicon data: mecab-ko-dic 2.1.1-20180720 (Apache 2.0), the version Lucene's Nori
/// analyser uses, compiled into a lattice codec for <c>ko</c> morphological analysis.
/// </summary>
/// <remarks>
/// This package holds data only and references neither LeanCorpus nor Rowles.Text. Register it
/// once, before creating analysers, with whichever of the two the application uses:
/// <code>
/// AnalyserFactory.UseLexicon(KoreanLexiconPack.LanguageCode, KoreanLexiconPack.Open, KoreanLexiconPack.Identity);
/// </code>
/// </remarks>
public static class KoreanLexiconPack
{
    /// <summary>The language this pack serves.</summary>
    public const string LanguageCode = "ko";

    /// <summary>The lexicon's identity, as the compiler recorded it in the codec.</summary>
    public static string Identity { get; } = "mecab-ko-dic/2.1.1-20180720+sha256:0d3b770531d13b3c";

    /// <summary>Opens the codec. The caller owns the stream.</summary>
    /// <returns>A stream over the embedded codec, read in place.</returns>
    /// <exception cref="InvalidOperationException">Thrown when this build of the pack has no data.</exception>
    public static Stream Open() => LexiconPackResource.Open(typeof(KoreanLexiconPack).Assembly, "ko.jlc");
}
