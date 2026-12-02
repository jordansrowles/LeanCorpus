using Rowles.LeanCorpus.Languages;

namespace Rowles.LeanCorpus.Chinese;

/// <summary>
/// Chinese lexicon data: jieba's <c>dict.txt</c> (MIT; 349,046 words with frequencies), for
/// <c>zh</c> word segmentation.
/// </summary>
/// <remarks>
/// This package holds data only and references neither LeanCorpus nor Rowles.Text. Register it
/// once, before creating analysers, with whichever of the two the application uses:
/// <code>
/// AnalyserFactory.UseLexicon(ChineseLexiconPack.LanguageCode, ChineseLexiconPack.Open, ChineseLexiconPack.Identity);
/// </code>
/// </remarks>
public static class ChineseLexiconPack
{
    /// <summary>The language this pack serves.</summary>
    public const string LanguageCode = "zh";

    /// <summary>The lexicon's identity: the jieba revision and the SHA-256 of the dictionary.</summary>
    public static string Identity { get; } = "jieba/67fa2e3+sha256:7197c3211ddd9896";

    /// <summary>Opens the dictionary. The caller owns the stream.</summary>
    /// <returns>A stream over the embedded dictionary, read in place.</returns>
    /// <exception cref="InvalidOperationException">Thrown when this build of the pack has no data.</exception>
    public static Stream Open() => LexiconPackResource.Open(typeof(ChineseLexiconPack).Assembly, "zh.dict.txt");
}
