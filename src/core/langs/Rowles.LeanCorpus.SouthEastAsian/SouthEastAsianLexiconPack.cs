using Rowles.LeanCorpus.Languages;

namespace Rowles.LeanCorpus.SouthEastAsian;

/// <summary>
/// Thai, Lao, Burmese and Khmer word lists from the ICU 79.1 break-iterator dictionaries (Unicode
/// licence v3; the Lao list is also BSD-2 and the Burmese list BSD-3), for <c>th</c>, <c>lo</c>,
/// <c>my</c> and <c>km</c> word segmentation.
/// </summary>
/// <remarks>
/// This package holds data only and references neither LeanCorpus nor Rowles.Text. Register the
/// languages the application analyses, once, before creating analysers:
/// <code>
/// foreach (var code in SouthEastAsianLexiconPack.LanguageCodes)
///     AnalyserFactory.UseLexicon(code, () => SouthEastAsianLexiconPack.Open(code), SouthEastAsianLexiconPack.GetIdentity(code));
/// </code>
/// </remarks>
public static class SouthEastAsianLexiconPack
{
    /// <summary>The identity of the Thai word list.</summary>
    public static string ThaiIdentity { get; } = "icu-thaidict/79.1+sha256:3166abde40c0f44a";

    /// <summary>The identity of the Lao word list.</summary>
    public static string LaoIdentity { get; } = "icu-laodict/79.1+sha256:3c876934a3fa8103";

    /// <summary>The identity of the Burmese word list.</summary>
    public static string BurmeseIdentity { get; } = "icu-burmesedict/79.1+sha256:61d8abc3d9102b2f";

    /// <summary>The identity of the Khmer word list.</summary>
    public static string KhmerIdentity { get; } = "icu-khmerdict/79.1+sha256:87bee2d17cd5148a";

    /// <summary>Gets the languages this pack serves: th, lo, my and km.</summary>
    public static IReadOnlyList<string> LanguageCodes { get; } = ["th", "lo", "my", "km"];

    /// <summary>Gets the identity of a language's word list.</summary>
    /// <param name="languageCode">th, lo, my or km.</param>
    /// <returns>The identity.</returns>
    /// <exception cref="ArgumentException">Thrown for another language.</exception>
    public static string GetIdentity(string languageCode) => languageCode switch
    {
        "th" => ThaiIdentity,
        "lo" => LaoIdentity,
        "my" => BurmeseIdentity,
        "km" => KhmerIdentity,
        _ => throw new ArgumentException($"This pack has no '{languageCode}' word list.", nameof(languageCode)),
    };

    /// <summary>Opens a language's word list. The caller owns the stream.</summary>
    /// <param name="languageCode">th, lo, my or km.</param>
    /// <returns>A stream over the embedded word list, read in place.</returns>
    /// <exception cref="ArgumentException">Thrown for another language.</exception>
    /// <exception cref="InvalidOperationException">Thrown when this build of the pack has no data.</exception>
    public static Stream Open(string languageCode)
    {
        _ = GetIdentity(languageCode);
        return LexiconPackResource.Open(typeof(SouthEastAsianLexiconPack).Assembly, $"{languageCode}.dict.txt");
    }
}
