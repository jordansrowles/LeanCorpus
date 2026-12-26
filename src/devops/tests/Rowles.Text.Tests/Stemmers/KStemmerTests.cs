using Rowles.LeanCorpus.Analysis.Stemmers;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

namespace Rowles.Text.Tests;
[Category(TestCategory.Unit)]
[Area(TestArea.Stemmers)]
public sealed class KStemmerTests
{
    private static readonly IKStemLexicon Lexicon = KStemLexicon.From(
    [
        "be", "berry", "box", "cat", "child", "church", "city", "create", "cry", "dance",
        "die", "dish", "do", "gas", "generalization", "generalize", "go", "goose", "happy", "have",
        "jump", "kind", "leaf", "lie", "live", "love", "make", "man", "mouse", "move",
        "national", "organize", "peach", "pie", "plan", "quick", "run", "sky", "smile", "stop",
        "tie", "tomato", "use", "woman", "wolf"
    ]);

    private readonly KStemmer _stemmer = new(Lexicon);

    [Theory(DisplayName = "KStemmer: Irregular Forms Return Exceptions")]
    [InlineData("children", "child")]
    [InlineData("women", "woman")]
    [InlineData("men", "man")]
    [InlineData("mice", "mouse")]
    [InlineData("geese", "goose")]
    [InlineData("leaves", "leaf")]
    [InlineData("wolves", "wolf")]
    [InlineData("was", "be")]
    [InlineData("were", "be")]
    [InlineData("been", "be")]
    [InlineData("had", "have")]
    [InlineData("did", "do")]
    [InlineData("went", "go")]
    [InlineData("made", "make")]
    [InlineData("dying", "die")]
    [InlineData("lying", "lie")]
    [InlineData("tying", "tie")]
    [InlineData("skies", "sky")]
    [InlineData("pies", "pie")]
    public void Stem_IrregularForms_ReturnsException(string input, string expected)
        => Assert.Equal(expected, _stemmer.Stem(input));

    [Fact(DisplayName = "KStemmer: An analyser gives the same stems as the stemmer")]
    public void Analyser_GivesTheStemsOfTheStemmer()
    {
        string[] endings =
        [
            "", "s", "es", "ies", "ed", "ing", "ization", "isation", "ation", "ations", "ness", "nesses", "fulness", "ment", "ity", "ities",
            "izer", "ize", "ised", "able", "ible", "ship", "hood", "ward", "fully", "ily", "er", "ors", "ism", "ist", "al", "ic", "en", "n", "h", "o",
        ];
        string[] roots =
        [
            "cat", "church", "cit", "danc", "generaliz", "happ", "national", "organ", "quick", "smil", "tomato", "wolf", "leeds", "corpus",
            "children", "women", "men", "feet", "teeth", "geese", "mice", "went", "gone", "saw", "known", "led", "taught",
        ];
        var lexicon = KStemLexicon.From(["cat", "church", "city", "dance", "generalize", "happy", "national", "organ", "organize", "quick", "smile", "tomato", "wolf", "child", "foot"]);
        var stemmer = new KStemmer(lexicon);
        var analyser = Rowles.LeanCorpus.Analysis.Analysers.StemmerAnalyser.KStem(lexicon);
        int changed = 0;
        foreach (string word in roots.SelectMany(root => endings.Select(ending => root + ending)))
        {
            string expected = stemmer.Stem(word);
            var sink = new MaterialisingTokenSink();
            analyser.Analyse(word, sink);
            Assert.Equal(expected, Assert.Single(sink.Tokens).Text);
            Span<char> output = new char[word.Length + 4];
            Assert.Equal(expected, output[..stemmer.StemPreLowered(word, output)].ToString());
            changed += expected == word ? 0 : 1;
        }

        Assert.True(changed > 100, $"{changed} words changed.");
        Assert.Equal(-1, stemmer.StemPreLowered("cats", new char[3]));
    }

    [Theory(DisplayName = "KStemmer: Plural Forms Return Base Form")]
    [InlineData("cats", "cat")]
    [InlineData("cities", "city")]
    [InlineData("cries", "cry")]
    [InlineData("berries", "berry")]
    [InlineData("churches", "church")]
    [InlineData("boxes", "box")]
    [InlineData("dishes", "dish")]
    [InlineData("peaches", "peach")]
    [InlineData("tomatoes", "tomato")]
    [InlineData("gases", "gas")]
    public void Stem_PluralForms_ReturnsBaseForm(string input, string expected)
        => Assert.Equal(expected, _stemmer.Stem(input));

    [Theory(DisplayName = "KStemmer: Past Tense Returns Base Form")]
    [InlineData("loved", "love")]
    [InlineData("jumped", "jump")]
    [InlineData("stopped", "stop")]
    [InlineData("planned", "plan")]
    [InlineData("smiled", "smile")]
    [InlineData("created", "create")]
    public void Stem_PastTense_ReturnsBaseForm(string input, string expected)
        => Assert.Equal(expected, _stemmer.Stem(input));

    [Theory(DisplayName = "KStemmer: Progressive Forms Return Base Form")]
    [InlineData("loving", "love")]
    [InlineData("jumping", "jump")]
    [InlineData("running", "run")]
    [InlineData("smiling", "smile")]
    [InlineData("living", "live")]
    [InlineData("moving", "move")]
    [InlineData("dancing", "dance")]
    public void Stem_ProgressiveForms_ReturnsBaseForm(string input, string expected)
        => Assert.Equal(expected, _stemmer.Stem(input));

    [Theory(DisplayName = "KStemmer: Derivational Forms Return Lexicon Base")]
    [InlineData("generalizations", "generalize")]
    [InlineData("nationalize", "national")]
    [InlineData("nationalism", "national")]
    [InlineData("happiness", "happy")]
    [InlineData("kindness", "kind")]
    [InlineData("quickly", "quick")]
    [InlineData("organization", "organize")]
    [InlineData("useful", "use")]
    [InlineData("useless", "use")]
    [InlineData("usefully", "use")]
    public void Stem_DerivationalForms_ReturnsLexiconBase(string input, string expected)
        => Assert.Equal(expected, _stemmer.Stem(input));

    [Theory(DisplayName = "KStemmer: Protected Words Return Self")]
    [InlineData("news")]
    [InlineData("proceed")]
    [InlineData("succeed")]
    [InlineData("exceed")]
    public void Stem_ProtectedWords_ReturnSelf(string word)
        => Assert.Equal(word, _stemmer.Stem(word));

    [Fact(DisplayName = "KStemmer: Null Input Throws")]
    public void Stem_NullInput_Throws()
        => Assert.Throws<ArgumentNullException>(() => _stemmer.Stem(null!));

    [Fact(DisplayName = "KStemmer: Mixed Case Normalises To Lower")]
    public void Stem_MixedCase_NormalisesToLower()
        => Assert.Equal("cat", _stemmer.Stem("CATS"));

    [Fact(DisplayName = "KStemmer: Null Lexicon Throws")]
    public void Ctor_NullLexicon_Throws()
        => Assert.Throws<ArgumentNullException>(() => new KStemmer(null!));

    [Fact(DisplayName = "KStemLexicon: FromFile Loads Lexicon From Disk")]
    public void KStemLexicon_FromFile_LoadsLexicon()
    {
        var lexicon = KStemLexicon.FromFile(ResolveLexiconPath("kstem-dict.txt"));
        Assert.True(lexicon.Contains("abandon"));
        Assert.True(lexicon.Contains(File.ReadLines(ResolveLexiconPath("kstem-dict.txt")).Last(static line => line.Trim().Length > 0).Trim()));
        Assert.False(lexicon.Contains("abandonedly"));
    }

    [Fact(DisplayName = "KStemmer: FromFile Lexicon Works End-to-End")]
    public void KStemmer_FromFileLexicon_StemsCorrectly()
    {
        var lexicon = KStemLexicon.FromFile(ResolveLexiconPath("kstem-dict.txt"));
        var stemmer = new KStemmer(lexicon);
        Assert.Equal("tie", stemmer.Stem("tying"));
        Assert.Equal("news", stemmer.Stem("news"));
        // Only the word list says that these end in a word.
        Assert.Equal("walk", stemmer.Stem("walked"));
        Assert.Equal("walked", new KStemmer(KStemLexicon.From(["other"])).Stem("walked"));
    }

    private static string ResolveLexiconPath(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "lexicons", fileName)))
            dir = dir.Parent;
        if (dir is null)
            throw new InvalidOperationException($"Could not find lexicons/{fileName}. Ensure the test is run from within the repository.");
        return Path.Combine(dir.FullName, "lexicons", fileName);
    }

    [Fact(DisplayName = "KStemmer: No Vowel Root With ed Suffix Returns Self")]
    public void Stem_NoVowelRootWithEdSuffix_ReturnsSelf()
    {
        // Root "bcdfg" has no vowels, so the -ed stripping rule (which requires
        // ContainsVowel on the root) is rejected and the word is unchanged.
        Assert.Equal("bcdfged", _stemmer.Stem("bcdfged"));
    }
}
