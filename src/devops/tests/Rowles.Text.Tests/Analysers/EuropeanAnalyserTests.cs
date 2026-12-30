using Rowles.LeanCorpus.Tests.Stemming;

namespace Rowles.Text.Tests;

/// <summary>
/// The Czech, Polish, Hungarian, Romanian, Swedish, Danish, Norwegian and Finnish analysers. That the stemmers equal
/// Snowball is tested in <c>SnowballConformanceTests</c>.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class EuropeanAnalyserTests
{
    /// <summary>The language, its Snowball algorithm, and whether its stems are folded.</summary>
    public static TheoryData<string, string, bool> Languages => new()
    {
        { "cs", "czech", true },
        { "pl", "polish", true },
        { "hu", "hungarian", true },
        { "ro", "romanian", true },
        { "sv", "swedish", false },
        { "da", "danish", false },
        { "no", "norwegian", false },
        { "fi", "finnish", false },
    };

    [Theory(DisplayName = "European languages: forms of a word give one term")]
    [InlineData("cs", "knih", "kniha knihy knihu knihou KNIHA")]
    [InlineData("cs", "mest", "město města městem městech mesto MĚSTEM")]
    [InlineData("cs", "prilis", "příliš prilis PŘÍLIŠ")]
    [InlineData("pl", "ksiazk", "książka książki książkę książką KSIĄŻKI")]
    [InlineData("pl", "lodz", "Łódź lodz ŁÓDŹ")]
    [InlineData("pl", "dom", "dom domu domem domy domów")]
    [InlineData("hu", "konyv", "könyv könyvek könyvet könyvben konyvben KÖNYVEKET")]
    [InlineData("ro", "oras", "oraș orașul oraşul orasul orașului ORAȘE")]
    [InlineData("ro", "national", "național naţional nationale NAȚIONAL")]
    [InlineData("sv", "flick", "flicka flickor flickorna FLICKORNAS")]
    [InlineData("sv", "böck", "böcker böckerna BÖCKER")]
    [InlineData("da", "dreng", "dreng drenge drengen DRENGENE")]
    [InlineData("da", "bøg", "bøger bøgerne BØGER")]
    [InlineData("no", "gutt", "gutt gutter gutten GUTTENE")]
    [InlineData("nb", "bøk", "bøker bøkene BØKER")]
    [InlineData("nn", "jent", "jenter jentene JENTENE")]
    [InlineData("fi", "talo", "talo talon talossa talosta taloon TALOJEN")]
    public void Forms_GiveOneTerm(string language, string term, string forms)
    {
        string[] terms = Terms(AnalyserFactory.Create(language), forms);

        Assert.Equal(forms.Split(' ').Length, terms.Length);
        Assert.All(terms, actual => Assert.Equal(term, actual));
    }

    [Theory(DisplayName = "European languages: without its accent, an ending can stay on the word")]
    [InlineData("pl", "domów", "dom", "domow")]
    [InlineData("hu", "könyvről", "konyv", "konyvrol")]
    public void EndingWithoutItsAccent_IsNotAlwaysKnown(string language, string word, string term, string withoutAccents)
    {
        Assert.Equal([term], Terms(AnalyserFactory.Create(language), word));
        Assert.Equal([withoutAccents], Terms(AnalyserFactory.Create(language), withoutAccents));
    }

    [Theory(DisplayName = "European languages: words that must not find each other")]
    [InlineData("sv", "vapen våpet")]
    [InlineData("sv", "här har")]
    [InlineData("da", "bøger bogen")]
    [InlineData("no", "før for")]
    [InlineData("fi", "näin nain")]
    [InlineData("pl", "dom kobieta")]
    [InlineData("cs", "hrad kniha")]
    public void DifferentWords_StayApart(string language, string words)
    {
        // Without stop words, which some of these are.
        string[] terms = Terms(new LanguageAnalyser(new Tokeniser(), [], Stemmer(language)), words);

        Assert.Equal(2, terms.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory(DisplayName = "European languages: every word of the Snowball list is stemmed, and then folded")]
    [MemberData(nameof(Languages))]
    public void WholeWordList_IsStemmedThenFolded(string language, string algorithm, bool folded)
    {
        var reference = SnowballReference.Create(algorithm);
        var stopWords = StopWords.ForLanguage(language)!.ToHashSet(StringComparer.Ordinal);
        var analyser = AnalyserFactory.Create(language);
        int checkedWords = 0, changedByFolding = 0;
        foreach (var (word, _) in SnowballFixtures.Vectors(algorithm))
        {
            var sink = new MaterialisingTokenSink();
            analyser.Analyse(word, sink);
            if (stopWords.Contains(word))
            {
                Assert.Empty(sink.Tokens);
                continue;
            }

            // A few words are split at a hyphen or an apostrophe.
            if (sink.Tokens.Count != 1 || sink.Tokens[0].StartOffset != 0 || sink.Tokens[0].EndOffset != word.Length)
                continue;
            string stem = reference.Stem(word);
            string expected = folded ? TextFolding.General.Fold(stem) : stem;
            Assert.Equal(expected, sink.Tokens[0].Text);
            checkedWords++;
            if (expected != stem)
                changedByFolding++;
        }

        Assert.True(checkedWords > 20_000, $"Only {checkedWords} words were checked.");
        Assert.Equal(folded, changedByFolding > 1_000);
    }

    [Theory(DisplayName = "European languages: stop words are removed, also in capitals")]
    [MemberData(nameof(Languages))]
    public void StopWords_AreRemoved(string language, string algorithm, bool folded)
    {
        var words = StopWords.ForLanguage(language);
        Assert.NotNull(words);
        Assert.Contains(language, StopWords.SupportedLanguages);
        Assert.InRange(words.Count, 90, 260);
        Assert.Equal(words.Count, words.Distinct(StringComparer.Ordinal).Count());

        var analyser = AnalyserFactory.Create(language);
        Assert.Empty(Terms(analyser, string.Join(' ', words)));
        Assert.Empty(Terms(analyser, string.Join(' ', words).ToUpperInvariant()));
        Assert.NotEqual(folded, algorithm is "swedish" or "danish" or "norwegian" or "finnish");
    }

    [Theory(DisplayName = "European languages: ordinary words that other lists remove are kept")]
    [InlineData("pl", "Ludwik XIV", 2)]
    [InlineData("pl", "nowe prof www", 3)]
    [InlineData("cs", "nové zprávy strana článku", 4)]
    [InlineData("hu", "cikk cikkek", 2)]
    public void OrdinaryWords_AreKept(string language, string text, int expected)
        => Assert.Equal(expected, Terms(AnalyserFactory.Create(language), text).Length);

    [Fact(DisplayName = "Norwegian: nb and nn are the same analyser as no")]
    public void Norwegian_HasOneIdentity()
    {
        const string Text = "Guttene såg på hundane frå vindauget, og jentene lo.";
        string[] expected = Terms(AnalyserFactory.Create("no"), Text);
        foreach (string code in new[] { "nb", "nn", "nb-NO", "nn-NO", "no-NO" })
        {
            Assert.Equal("rowles-analysis/no/3.2.0", AnalyserFactory.GetDefaultAnalysisId(code));
            Assert.Equal(expected, Terms(AnalyserFactory.Create(code), Text));
            Assert.Same(StopWords.Norwegian, StopWords.ForLanguage(code));
        }
    }

    [Theory(DisplayName = "European languages: typed text gets the letters of the index")]
    [InlineData("cs", "PŘÍL", "pril")]
    [InlineData("pl", "ŁÓD", "lod")]
    [InlineData("hu", "KÖNY", "kony")]
    [InlineData("ro", "ORAŞ", "oras")]
    [InlineData("sv", "BÖCK", "böck")]
    [InlineData("da", "BØG", "bøg")]
    [InlineData("no", "ÅLES", "åles")]
    [InlineData("fi", "ÄÄNE", "ääne")]
    public void TypedText_GetsTheLettersOfTheIndex(string language, string typed, string expected)
    {
        Assert.True(((ITermNormaliser)AnalyserFactory.Create(language)).TryNormalise(typed, out string normalised));
        Assert.Equal(expected, normalised);
    }

    [Fact(DisplayName = "Romanian: the stemmer alone writes typed cedilla letters with a comma")]
    public void RomanianStemmer_ChangesTypedLetters()
    {
        Assert.True(((ITermNormaliser)new RomanianStemmer()).TryNormalise("ţaraş", out string normalised));
        Assert.Equal("țaraș", normalised);
        Assert.Equal(new RomanianStemmer().Stem("orașul"), new RomanianStemmer().Stem("oraşul"));
    }

    private static ISpanStemmer Stemmer(string language) => language switch
    {
        "cs" => new CzechStemmer(),
        "pl" => new PolishStemmer(),
        "sv" => new SwedishStemmer(),
        "da" => new DanishStemmer(),
        "no" => new NorwegianStemmer(),
        "fi" => new FinnishStemmer(),
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Not used here."),
    };

    private static string[] Terms(IAnalyser analyser, string text)
    {
        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);
        return [.. sink.Tokens.Select(static token => token.Text)];
    }
}
