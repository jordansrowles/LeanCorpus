using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Stemmers;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// Contains unit tests for Extended Language Analyser.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class ExtendedLanguageAnalyserTests
{
    /// <summary>
    /// Verifies the New Languages: Remove Stop Words And Produce Tokens scenario.
    /// </summary>
    /// <param name="code">The code value for the test case.</param>
    /// <param name="text">The text value for the test case.</param>
    [Theory(DisplayName = "New Languages: Remove Stop Words And Produce Tokens")]
    [InlineData("es", "Las casas grandes son muy bonitas", "cas grand bonit")]
    [InlineData("it", "Le case grandi sono molto belle", "cas grand molt bell")]
    [InlineData("pt", "As casas grandes são muito bonitas", "cas grand bonit")]
    [InlineData("nl", "De grote huizen zijn erg mooi", "grote huis erg mooi")]
    [InlineData("ar", "البيوت الكبيرة جميلة جدا", "بيوت كبير جميل")]
    [InlineData("sk", "Veľké domy sú veľmi pekné", "veľk dom vel pekn")]
    public void NewLanguages_RemoveStopWordsAndProduceTokens(string code, string text, string expected)
        => Assert.Equal(expected, string.Join(' ', Analyse(code, text)));

    /// <summary>
    /// Verifies the Cjk Languages: Produce Bigram Tokens And Skip Stemming scenario.
    /// </summary>
    /// <param name="code">The code value for the test case.</param>
    /// <param name="text">The text value for the test case.</param>
    [Theory(DisplayName = "Cjk Languages: Divide Into Words And Skip Stemming")]
    [InlineData("ja", "これは日本語のテストです", "日本語 テスト")]
    [InlineData("ko", "이것은 한국어 테스트입니다", "이것은 한국어 테스트입니다")]
    public void CjkLanguages_DivideIntoWordsAndSkipStemming(string code, string text, string expected)
        => Assert.Equal(expected, string.Join(' ', Analyse(code, text)));

    /// <summary>
    /// Verifies the Bcp 47: Region And Case Are Normalised scenario.
    /// </summary>
    /// <param name="requested">The requested value for the test case.</param>
    /// <param name="expectedPrimary">The expectedPrimary value for the test case.</param>
    [Theory(DisplayName = "Bcp 47: Region And Case Are Normalised")]
    [InlineData("pt-BR", "pt")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("en-GB", "en")]
    [InlineData("DE", "de")]
    public void Bcp47_RegionAndCaseAreNormalised(string requested, string expectedPrimary)
    {
        // Both the factory and the stop word lookup should resolve to the same primary subtag.
        var analyser = expectedPrimary == "zh"
            ? AnalyserFactory.CreateWithLexicon(requested, LexiconFixtures.Fixture("zh"))
            : AnalyserFactory.Create(requested);
        Assert.NotNull(analyser);
        // Each language does something of its own with one of these.
        const string sample = "Running häuser 中华人民 falando the und os";
        Assert.Equal(Analyse(expectedPrimary, sample), Analyse(requested, sample));
        foreach (string other in new[] { "en", "de", "pt", "zh" }.Except([expectedPrimary]))
            Assert.NotEqual(Analyse(other, sample), Analyse(requested, sample));

        var stops = StopWords.ForLanguage(requested);
        Assert.NotNull(stops);
        Assert.Same(StopWords.ForLanguage(expectedPrimary), stops);
    }

    /// <summary>
    /// Verifies the Factory: Supported Languages Contains All Twelve scenario.
    [Fact(DisplayName = "Factory: Supported Languages Contains Expected Codes")]
    public void Factory_SupportedLanguages_ContainsExpectedCodes()
    {
        var supported = AnalyserFactory.SupportedLanguages;
        foreach (var code in new[] { "en", "fr", "de", "es", "it", "pt", "nl", "ru", "ar", "zh", "ja", "ko", "sk" })
            Assert.Contains(code, supported);
    }

    /// <summary>
    /// Verifies the Factory: Unsupported Language Throws With Helpful Message scenario.
    /// </summary>
    [Fact(DisplayName = "Factory: Unsupported Language Throws With Helpful Message")]
    public void Factory_UnsupportedLanguage_ThrowsWithHelpfulMessage()
    {
        var ex = Assert.Throws<NotSupportedException>(() => AnalyserFactory.Create("xx"));
        Assert.Contains("xx", ex.Message);
        Assert.Contains("Supported", ex.Message);
    }

    /// <summary>
    /// Verifies the Spanish Stemmer: Removes Common Suffixes scenario.
    /// </summary>
    [Fact(DisplayName = "Spanish Stemmer: Removes Common Suffixes")]
    public void SpanishStemmer_RemovesCommonSuffixes()
    {
        var s = new SpanishStemmer();
        Assert.Equal("habl", s.Stem("hablando"));
        Assert.Equal("com", s.Stem("comer"));
    }

    /// <summary>
    /// Verifies the Italian Stemmer: Handles Gender And Number scenario.
    /// </summary>
    [Fact(DisplayName = "Italian Stemmer: Handles Gender And Number")]
    public void ItalianStemmer_HandlesGenderAndNumber()
    {
        var s = new ItalianStemmer();
        Assert.All(new[] { "gatto", "gatta", "gatti", "gatte" }, word => Assert.Equal("gatt", s.Stem(word)));
    }

    /// <summary>
    /// Verifies the Portuguese Stemmer: Strips Verb Endings scenario.
    /// </summary>
    [Fact(DisplayName = "Portuguese Stemmer: Strips Verb Endings")]
    public void PortugueseStemmer_StripsVerbEndings()
    {
        var s = new PortugueseStemmer();
        Assert.All(new[] { "falar", "falando", "falou", "falamos" }, word => Assert.Equal("fal", s.Stem(word)));
    }

    /// <summary>
    /// Verifies the Dutch Stemmer: Strips Common Suffixes scenario.
    /// </summary>
    [Fact(DisplayName = "Dutch Stemmer: Strips Common Suffixes")]
    public void DutchStemmer_StripsCommonSuffixes()
    {
        var s = new DutchStemmer();
        Assert.Equal("loop", s.Stem("lopen"));
        Assert.Equal("huis", s.Stem("huizen"));
        Assert.Equal("boek", s.Stem("boeken"));
    }

    /// <summary>
    /// Verifies the Arabic Stemmer: Strips Definite Article And Common Prefixes scenario.
    /// </summary>
    [Fact(DisplayName = "Arabic Stemmer: Strips Definite Article And Common Prefixes")]
    public void ArabicStemmer_StripsDefiniteArticleAndCommonPrefixes()
    {
        var s = new ArabicStemmer();
        // The article, then "and the", "with the", "like the" and "for": the root letter that follows stays.
        Assert.All(new[] { "الكتاب", "وكتابها", "كالكتاب", "بكتابي", "فكتابكم" },
            word => Assert.Equal("كتاب", s.Stem(word)));
    }

    /// <summary>
    /// Verifies the Identity Stemmers: Return Input Unchanged scenario.
    /// </summary>
    /// <param name="lang">The lang value for the test case.</param>
    [Theory(DisplayName = "Identity Stemmers: Return Input Unchanged")]
    [InlineData("zh")]
    [InlineData("ja")]
    [InlineData("ko")]
    public void IdentityStemmers_ReturnInputUnchanged(string lang)
    {
        string result = lang switch
        {
            "zh" => new ChineseStemmer().Stem("猫"),
            "ja" => new JapaneseStemmer().Stem("猫"),
            "ko" => new KoreanStemmer().Stem("猫"),
            _ => throw new InvalidOperationException()
        };
        Assert.Equal("猫", result);
    }

    /// <summary>
    /// Verifies the German Stemmer: Folds Umlauts And Sharp S scenario.
    /// </summary>
    [Fact(DisplayName = "German Stemmer: Folds Umlauts And Sharp S")]
    public void GermanStemmer_FoldsUmlautsAndSharpS()
    {
        var s = new GermanStemmer();
        Assert.Equal("haus", s.Stem("häuser"));
        // ß → ss expansion exercised here.
        var stemmed = s.Stem("straße");
        Assert.StartsWith("strass", stemmed);
    }

    /// <summary>
    /// Verifies the Slovak Stemmer: Strips Common Suffixes scenario.
    /// </summary>
    [Fact(DisplayName = "Slovak Stemmer: Strips Common Suffixes")]
    public void SlovakStemmer_StripsCommonSuffixes()
    {
        var s = new SlovakStemmer();
        Assert.Equal("dom", s.Stem("domov"));
        Assert.Equal("zen", s.Stem("zenami"));
        Assert.Equal("mest", s.Stem("mestami"));
    }

    /// <summary>
    /// Verifies the Slovak Stop Words: Registered And Contains Common Words scenario.
    /// </summary>
    [Fact(DisplayName = "Slovak Stop Words: Registered And Contains Common Words")]
    public void SlovakStopWords_RegisteredAndContainsCommonWords()
    {
        var stops = StopWords.ForLanguage("sk");
        Assert.NotNull(stops);
        Assert.Contains("a", stops);
        Assert.Contains("je", stops);
        Assert.Contains("sú", stops);
    }

    private static string[] Analyse(string language, string text)
    {
        var sink = new MaterialisingTokenSink();
        // Chinese has no built-in lexicon.
        var analyser = language.StartsWith("zh", StringComparison.Ordinal)
            ? AnalyserFactory.CreateWithLexicon(language, LexiconFixtures.Fixture("zh"))
            : AnalyserFactory.Create(language);
        analyser.Analyse(text, sink);
        return [.. sink.Tokens.Select(static token => token.Text)];
    }
}
