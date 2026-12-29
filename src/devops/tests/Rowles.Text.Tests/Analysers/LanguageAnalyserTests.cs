using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Stemmers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// Contains unit tests for Language Analyser.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class LanguageAnalyserTests
{
    private static LanguageLexicon ChineseCompounds() => LanguageLexicon.FromStream("zh",
        static () => new MemoryStream("中华 50\n人民 300\n共和国 60\n世界 100\n"u8.ToArray()), "test-zh-compounds");

    /// <summary>
    /// Verifies the Factory Create: English Stems And Removes Stop Words scenario.
    /// </summary>
    [Fact(DisplayName = "Factory Create: English Stems And Removes Stop Words")]
    public void FactoryCreate_English_StemsAndRemovesStopWords()
    {
        var analyser = AnalyserFactory.Create("en");
        var matSink = new MaterialisingTokenSink();
        analyser.Analyse("The running foxes jumped over the lazy dogs", matSink);
        var tokens = matSink.Tokens;

        var texts = tokens.Select(t => t.Text).ToList();
        // "the" is a stop word and should be removed
        Assert.DoesNotContain("the", texts);
        Assert.Contains("run", texts); // "running" -> "run" via Porter
        Assert.Contains("fox", texts); // "foxes" -> "fox"
        Assert.Contains("jump", texts); // "jumped" -> "jump"
    }

    /// <summary>
    /// Verifies the French Analyser: Stems And Removes Stop Words scenario.
    /// </summary>
    [Fact(DisplayName = "French Analyser: Stems And Removes Stop Words")]
    public void FrenchAnalyser_StemsAndRemovesStopWords()
    {
        var analyser = AnalyserFactory.Create("fr");
        var matSink = new MaterialisingTokenSink();
        analyser.Analyse("Les maisons sont grandes et belles", matSink);
        var tokens = matSink.Tokens;

        var texts = tokens.Select(t => t.Text).ToList();
        Assert.Equal(["maison", "grand", "bel"], texts);
    }

    /// <summary>
    /// Verifies the German Analyser: Normalises Umlauts And Stems scenario.
    /// </summary>
    [Fact(DisplayName = "German Analyser: Normalises Umlauts And Stems")]
    public void GermanAnalyser_NormalisesUmlautsAndStems()
    {
        var analyser = AnalyserFactory.Create("de");
        var matSink = new MaterialisingTokenSink();
        analyser.Analyse("Die Häuser und Straßen sind schön", matSink);
        var tokens = matSink.Tokens;

        var texts = tokens.Select(t => t.Text).ToList();
        Assert.Equal(["haus", "strass", "schon"], texts);
    }

    /// <summary>
    /// Verifies the Russian Analyser: Removes Stop Words And Stems scenario.
    /// </summary>
    [Fact(DisplayName = "Russian Analyser: Removes Stop Words And Stems")]
    public void RussianAnalyser_RemovesStopWordsAndStems()
    {
        var analyser = AnalyserFactory.Create("ru");
        var matSink = new MaterialisingTokenSink();
        analyser.Analyse("Это большой и красивый город", matSink);
        var tokens = matSink.Tokens;

        var texts = tokens.Select(t => t.Text).ToList();
        Assert.Equal(["больш", "красив", "город"], texts);
    }

    /// <summary>
    /// Verifies the Chinese Analyser: Lexicon-based segmentation scenario.
    /// </summary>
    [Fact(DisplayName = "Chinese Analyser: Lexicon segmentation")]
    public void ChineseAnalyser_UsesLexiconSegmentation()
    {
        var analyser = AnalyserFactory.CreateWithLexicon("zh", ChineseCompounds());
        var matSink = new MaterialisingTokenSink();
        analyser.Analyse("\u4E2D\u534E\u4EBA\u6C11\u5171\u548C\u56FD", matSink);
        var tokens = matSink.Tokens;

        // Lexicon contains 中华, 人民, 共和国; segmentation should produce those compounds
        var texts = tokens.Select(t => t.Text).ToList();
        Assert.Equal(["\u4E2D\u534E", "\u4EBA\u6C11", "\u5171\u548C\u56FD"], texts);
    }

    /// <summary>
    /// Verifies the Chinese Analyser: Mixed CJK And Latin scenario.
    /// </summary>
    [Fact(DisplayName = "Chinese Analyser: Mixed CJK And Latin")]
    public void ChineseAnalyser_MixedCJKAndLatin()
    {
        var analyser = AnalyserFactory.CreateWithLexicon("zh", ChineseCompounds());
        var matSink = new MaterialisingTokenSink();
        analyser.Analyse("Hello \u4E16\u754C World", matSink);
        var tokens = matSink.Tokens;

        var texts = tokens.Select(t => t.Text).ToList();
        Assert.Contains("hello", texts);
        Assert.Contains("\u4E16\u754C", texts); // 世界 (lexicon compound)
        Assert.Contains("world", texts);
    }
    /// <summary>
    /// Verifies the Analyser Factory: Unsupported Language Throws scenario.
    /// </summary>
    [Fact(DisplayName = "Analyser Factory: Unsupported Language Throws")]
    public void AnalyserFactory_UnsupportedLanguage_Throws()
    {
        Assert.Throws<NotSupportedException>(() => AnalyserFactory.Create("xx"));
    }

    /// <summary>
    /// Verifies the Analyser Factory: Supported Languages Contains Expected scenario.
    /// </summary>
    [Fact(DisplayName = "Analyser Factory: Supported Languages Contains Expected")]
    public void AnalyserFactory_SupportedLanguages_ContainsExpected()
    {
        var supported = AnalyserFactory.SupportedLanguages;
        Assert.Contains("en", supported);
        Assert.Contains("fr", supported);
        Assert.Contains("de", supported);
        Assert.Contains("ru", supported);
        Assert.Contains("zh", supported);
    }

    /// <summary>
    /// Verifies the CJK Bigram Tokeniser: Single Character Emits Unigram scenario.
    /// </summary>
    [Fact(DisplayName = "CJK Bigram Tokeniser: Single Character Emits Unigram")]
    public void CJKBigramTokeniser_SingleCharacter_EmitsUnigram()
    {
        var tokeniser = new CJKBigramTokeniser();
        var matSink = new MaterialisingTokenSink();
        tokeniser.Tokenise("猫", matSink);
        var tokens = matSink.Tokens;

        Assert.Single(tokens);
        Assert.Equal("猫", tokens[0].Text);
    }

    /// <summary>
    /// Verifies the Stop Words: For Language Returns Correct Lists scenario.
    /// </summary>
    [Fact(DisplayName = "Stop Words: For Language Returns Correct Lists")]
    public void StopWords_ForLanguage_ReturnsCorrectLists()
    {
        Assert.Contains("the", StopWords.ForLanguage("en")!);
        Assert.DoesNotContain("und", StopWords.ForLanguage("en")!);
        Assert.Contains("les", StopWords.ForLanguage("fr")!);
        Assert.DoesNotContain("the", StopWords.ForLanguage("fr")!);
        Assert.Contains("und", StopWords.ForLanguage("de")!);
        Assert.DoesNotContain("les", StopWords.ForLanguage("de")!);
        Assert.Contains("и", StopWords.ForLanguage("ru")!);
        Assert.DoesNotContain("the", StopWords.ForLanguage("ru")!);
        Assert.Contains("的", StopWords.ForLanguage("zh")!);
        Assert.DoesNotContain("the", StopWords.ForLanguage("zh")!);
        Assert.Contains("ktorý", StopWords.ForLanguage("sk")!);
        Assert.DoesNotContain("the", StopWords.ForLanguage("sk")!);
        Assert.Null(StopWords.ForLanguage("xx"));
    }

    /// <summary>
    /// Verifies the English Stemmer: Known Words scenario.
    /// </summary>
    [Fact(DisplayName = "English Stemmer: Known Words")]
    public void EnglishStemmer_KnownWords()
    {
        var stemmer = new EnglishStemmer();
        Assert.Equal("connect", stemmer.Stem("connected"));
        Assert.Equal("run", stemmer.Stem("running"));
        AssertStemsInto(stemmer, "connected", "connect");
        AssertStemsInto(stemmer, "running", "run");
    }

    /// <summary>
    /// Verifies the German Stemmer: Known Words scenario.
    /// </summary>
    [Fact(DisplayName = "German Stemmer: Known Words")]
    public void GermanStemmer_KnownWords()
    {
        var stemmer = new GermanStemmer();
        // "häuser" → umlaut normalised, then "er" suffix removed → "haus"
        Assert.Equal("haus", stemmer.Stem("häuser"));
        AssertStemsInto(stemmer, "häuser", "haus");
    }

    /// <summary>
    /// Verifies the French Stemmer: Known Words scenario.
    /// </summary>
    [Fact(DisplayName = "French Stemmer: Known Words")]
    public void FrenchStemmer_KnownWords()
    {
        var stemmer = new FrenchStemmer();
        // "manger" → remove "er" → "mang"
        Assert.Equal("mang", stemmer.Stem("manger"));
        AssertStemsInto(stemmer, "manger", "mang");
    }

    /// <summary>The call that the analysis itself uses, which writes into a buffer.</summary>
    private static void AssertStemsInto(ISpanStemmer stemmer, string word, string expected)
    {
        Span<char> output = stackalloc char[word.Length + 8];
        Assert.Equal(expected, output[..stemmer.Stem(word, output)].ToString());
    }
}
