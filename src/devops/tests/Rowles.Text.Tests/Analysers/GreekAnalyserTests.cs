using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Stemmers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Tests.Stemming;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// The Greek analyser. Expected stems come from the official Snowball word list, and the stop words from Apache Lucene.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class GreekAnalyserTests
{
    // Lucene's list as it is published: without accents, and with σ at the end of a word.
    private const string LuceneStopWords =
        "ο η το οι τα του τησ των τον την και κι κ ειμαι εισαι ειναι ειμαστε ειστε στο στον στη στην μα αλλα απο για προσ με σε ωσ παρα αντι κατα μετα θα να δε " +
        "δεν μη μην επι ενω εαν αν τοτε που πωσ ποιοσ ποια ποιο ποιοι ποιεσ ποιων ποιουσ αυτοσ αυτη αυτο αυτοι αυτων αυτουσ αυτεσ αυτα εκεινοσ εκεινη εκεινο εκεινοι εκεινεσ εκεινα εκεινων εκεινουσ οπωσ ομωσ ισωσ οσο οτι";

    [Theory(DisplayName = "Greek: forms and spellings of a word give one term")]
    [InlineData("λογ", "λόγος λόγοι λόγου λογος ΛΟΓΟΣ Λόγος")]
    [InlineData("ανθρωπ", "άνθρωπος άνθρωποι ανθρώπων άνθρωπο ΑΝΘΡΩΠΟΣ ανθρωπος")]
    [InlineData("ανθρωπ", "ἄνθρωπος ἀνθρώπων Ἄνθρωπος")] // The older spelling with breathing marks.
    [InlineData("δρομ", "δρόμος δρόμοι δρόμους ΔΡΟΜΟΥΣ")]
    [InlineData("πολ", "πόλη πόλεις πόλης ΠΟΛΕΙΣ")]
    [InlineData("μουσει", "μουσείο μουσεία μουσείου")]
    [InlineData("θαλασσ", "θάλασσα θάλασσες ΘΑΛΑΣΣΑ")]
    public void Forms_GiveOneTerm(string term, string forms)
    {
        foreach (string form in new[] { forms, forms.Normalize(NormalizationForm.FormD) })
            Assert.All(Terms(AnalyserFactory.Create("el"), form), actual => Assert.Equal(term, actual));
        Assert.Equal(forms.Split(' ').Length, Terms(AnalyserFactory.Create("el"), forms).Length);
    }

    [Fact(DisplayName = "Greek: words that Snowball keeps apart stay apart")]
    public void KnownGaps_StayApart()
    {
        // Reported as snowballstem/snowball#344. A later Snowball that joins them needs a new analyser version.
        Assert.Equal(["βιβλι", "βιβλ"], Terms(AnalyserFactory.Create("el"), "βιβλίο βιβλία"));
        Assert.Equal(["λογ", "λογικ"], Terms(AnalyserFactory.Create("el"), "λόγος λογικός"));
    }

    [Fact(DisplayName = "Greek: every word of the Snowball list is folded, then stemmed")]
    public void WordList_IsFoldedThenStemmed()
    {
        var reference = SnowballReference.Create("greek");
        var tokenised = new Analyser(new Tokeniser());
        var stopWords = LuceneStopWords.Split(' ').ToHashSet(StringComparer.Ordinal);
        var analyser = AnalyserFactory.Create("el");
        int compared = 0, empty = 0;
        var wrong = new List<string>();
        foreach (var (word, _) in SnowballFixtures.Vectors("greek"))
        {
            // An accent that stands alone as an apostrophe splits a few words.
            if (Terms(tokenised, word) is not [var whole] || whole != word)
                continue;
            string plain = RemoveAccents(word);
            if (stopWords.Contains(plain))
                continue;
            string stem = reference.Stem(plain);
            if (stem.Length == 0)
                empty++;
            string expected = stem.Length == 0 ? plain : stem;
            compared++;
            if (Terms(analyser, word) is not [var actual] || actual != expected)
                wrong.Add($"{word}: {string.Join(',', Terms(analyser, word))} instead of {expected}");
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} of {compared}: {string.Join("; ", wrong.Take(20))}");
        Assert.True(compared > 90_000 && empty > 30, $"Only {compared} words, {empty} without a stem.");
    }

    [Fact(DisplayName = "Greek: words without a stem are kept, and do not find each other")]
    public void EmptyStem_KeepsTheWord()
    {
        string[] words = ["ίδιο", "ιστός", "ιού", "όταν"];
        Assert.All(words, static word => Assert.Equal(string.Empty, new GreekStemmer().Stem(word)));

        string[] expected = ["ιδιο", "ιστοσ", "ιου", "οταν"];
        Assert.Equal(expected, Terms(AnalyserFactory.Create("el"), string.Join(' ', words)));
        // The same rule holds for a pipeline of one's own.
        var own = new Analyser(new Tokeniser(), new TextFoldingFilter(), new StemTokenFilter(new GreekStemmer()));
        Assert.Equal(expected, Terms(own, string.Join(' ', words)));
        Assert.Equal(expected, Terms(own.CreateThreadLocalAnalyser(), string.Join(' ', words)));
    }

    [Fact(DisplayName = "Greek: stop words are Lucene's, and are removed in every spelling")]
    public void StopWords_AreRemovedInEverySpelling()
    {
        string[] lucene = LuceneStopWords.Split(' ');
        Assert.Equal(75, lucene.Length);
        Assert.Equal(lucene, StopWords.Greek.Select(RemoveAccents));
        Assert.Same(StopWords.Greek, StopWords.ForLanguage("el-GR"));
        Assert.Contains("el", StopWords.SupportedLanguages);
        // Normal spelling: σ never ends a word.
        Assert.DoesNotContain(StopWords.Greek, static word => word.EndsWith('σ'));

        var analyser = AnalyserFactory.Create("el");
        foreach (string text in new[] { string.Join(' ', StopWords.Greek), LuceneStopWords, LuceneStopWords.ToUpperInvariant() })
            Assert.Empty(Terms(analyser, text));
        Assert.Equal(["σπιτ"], Terms(analyser, "Το σπίτι"));
    }

    [Fact(DisplayName = "Greek: tokens keep the place of the original word")]
    public void Tokens_KeepTheirPlace()
    {
        var sink = new MaterialisingTokenSink();
        AnalyserFactory.Create("el").Analyse("Ο λο\u0301γος και η θάλασσα", sink);

        Assert.Equal(["λογ", "θαλασσ"], sink.Tokens.Select(static token => token.Text));
        Assert.Equal([(2, 8), (15, 22)], sink.Tokens.Select(static token => (token.StartOffset, token.EndOffset)));
        Assert.Equal([2, 3], sink.Tokens.Select(static token => token.PositionIncrement));
    }

    [Fact(DisplayName = "Greek: a pipeline without the stemmer is still folded")]
    public void WithoutStemmer_IsFolded()
    {
        var analyser = AnalyserFactory.Create("el", stemmer: null);
        Assert.Equal(["λογοσ", "λογοσ"], Terms(analyser, "ο λόγος, Ο ΛΟΓΟΣ"));
        Assert.Null(((IAnalysisIdentityProvider)analyser).AnalysisId);
        Assert.Equal(["λογοσ"], Terms(((IThreadLocalAnalyser)analyser).CreateThreadLocalAnalyser(), "ο λόγος"));
    }

    [Theory(DisplayName = "Greek: typed text gets the letters of the index")]
    [InlineData("ΛΌΓ", "λογ")]
    [InlineData("λόγος", "λογοσ")]
    [InlineData("Ἄνθρ", "ανθρ")]
    [InlineData("της", "τησ")]
    public void TypedText_GetsTheLettersOfTheIndex(string typed, string expected)
    {
        Assert.True(((ITermNormaliser)AnalyserFactory.Create("el")).TryNormalise(typed, out string normalised));
        Assert.Equal(expected, normalised);
    }

    [Fact(DisplayName = "Greek: the letters of the stemmer alone match Snowball's first step")]
    public void StemmerLetters_MatchTheReference()
    {
        var reference = SnowballReference.Create("greek");
        ITermNormaliser stemmer = new GreekStemmer();
        int changed = 0;
        for (char letter = '\u0370'; letter < '\u0400'; letter++)
        {
            char lower = char.ToLowerInvariant(letter);
            // Only the letter step touches a word that ends in ξξξ.
            string word = "ξξξ" + lower + "ξξξ";
            Assert.True(stemmer.TryNormalise(word, out string normalised));
            Assert.Equal(reference.Stem(word), normalised);
            if (normalised != word)
                changed++;
        }
        Assert.True(changed >= 12, $"Only {changed} letters changed.");
    }

    private static string[] Terms(IAnalyser analyser, string text)
    {
        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);
        return [.. sink.Tokens.Select(static token => token.Text)];
    }

    /// <summary>Folds Greek with .NET's own Unicode data, not with the code under test.</summary>
    private static string RemoveAccents(string word) =>
        string.Concat(word.Normalize(NormalizationForm.FormD)
            .Where(static letter => CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark)).Replace('ς', 'σ');
}
