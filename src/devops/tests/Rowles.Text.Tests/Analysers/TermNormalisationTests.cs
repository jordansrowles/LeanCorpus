#pragma warning disable CS0618 // The obsolete accent filter is tested until it is removed.
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Stemmers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Tests.Stemming;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>Checks how analysers prepare the typed part of a wildcard or range: same letters as the index, no stemming.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class TermNormalisationTests
{
    [Theory(DisplayName = "Language analysers: One typed word gets the letters of the index and keeps its ending")]
    [InlineData("en", "Universities", "universities")]
    [InlineData("en", "THE", "the")]
    [InlineData("fr", "Télévis", "télévis")]
    [InlineData("de", "Häuser", "hauser")]
    [InlineData("de", "HAEUSER", "hauser")]
    [InlineData("de", "Straß", "strass")]
    [InlineData("de", "Quelle", "quelle")]
    [InlineData("de", "Treue", "treue")]
    [InlineData("de", "Bayer", "bayer")]
    [InlineData("es", "Corazón", "corazon")]
    [InlineData("es", "Pingüino", "pingüino")]
    [InlineData("es", "Niño", "niño")]
    [InlineData("it", "Perché", "perchè")]
    [InlineData("pt", "Ação", "ação")]
    [InlineData("nl", "Coördin", "coördin")]
    [InlineData("ru", "Ёлки", "елки")]
    [InlineData("ar", "أحمد", "احمد")]
    [InlineData("ar", "مُؤمن", "مومن")]
    [InlineData("ar", "٢٠٢٦", "2026")]
    [InlineData("ar", "ﻻعب", "لاعب")]
    [InlineData("sk", "Mačky", "mačky")]
    [InlineData("zh", "中国", "中国")]
    [InlineData("ja", "東京", "東京")]
    [InlineData("ko", "서울", "서울")]
    [InlineData("th", "กรุงเทพ", "กรุงเทพ")]
    public void LanguageAnalyser_PreparesOneWord(string language, string typed, string expected)
    {
        IAnalyser analyser = AnalyserFactory.Create(language);

        Assert.Equal(expected, Normalise(analyser, typed));
        Assert.Equal(expected, Normalise(((IThreadLocalAnalyser)analyser).CreateThreadLocalAnalyser(), typed));
        Assert.Equal(expected, Normalise(AnalysisIdentity.Assign(analyser, "test/language/1"), typed));
    }

    [Fact(DisplayName = "Every built-in analyser prepares one word, and its copies do too")]
    public void EveryBuiltInAnalyser_PreparesOneWord()
    {
        (IAnalyser Analyser, string Expected)[] analysers =
        [
            (new StandardAnalyser(), "york"),
            (new StemmedAnalyser(), "york"),
            (new IcuAnalyser(), "york"),
            (new SimpleAnalyser(), "york"),
            (new WhitespaceAnalyser(), "York"),
            (new KeywordAnalyser(), "York"),
            (StemmerAnalyser.Porter(), "york"),
            (StemmerAnalyser.LightEnglish(), "york"),
            (new LanguageAnalyser(new Tokeniser(), null, new GermanStemmer()), "york"),
            (new Analyser(new WhitespaceTokeniser()), "York"),
        ];

        foreach (var (analyser, expected) in analysers)
        {
            Assert.Equal(expected, Normalise(analyser, "York"));
            Assert.Equal(expected, Normalise(((IThreadLocalAnalyser)analyser).CreateThreadLocalAnalyser(), "York"));
        }

        foreach (string language in AnalyserFactory.SupportedLanguages)
            Assert.IsAssignableFrom<ITermNormaliser>(AnalyserFactory.Create(language));
    }

    [Theory(DisplayName = "Text that is not exactly one word is refused")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("foo-bar")]
    [InlineData("foo!")]
    [InlineData(" foo")]
    [InlineData("foo bar")]
    public void MoreOrLessThanOneWord_IsRefused(string typed)
    {
        foreach (IAnalyser analyser in new IAnalyser[] { AnalyserFactory.Create("en"), new StemmedAnalyser(), StemmerAnalyser.Porter(), new SimpleAnalyser() })
        {
            Assert.False(((ITermNormaliser)analyser).TryNormalise(typed, out string normalised));
            Assert.Equal(string.Empty, normalised);
        }
    }

    [Fact(DisplayName = "A pipeline applies the filters that change letters and ignores those that only remove words or endings")]
    public void Pipeline_AppliesLetterFilters()
    {
        IAnalyser analyser = new Analyser(
            new Tokeniser(),
            new LowercaseFilter(),
            new AccentFoldingFilter(),
            new StopWordFilter(["cafes"]),
            new LengthFilter(1, 3),
            new PorterStemmerFilter());

        Assert.Equal("cafes", Normalise(analyser, "CAFÉS"));
    }

    [Fact(DisplayName = "A pipeline with a filter that cannot prepare part of a word refuses instead of guessing")]
    public void Pipeline_UnknownFilter_IsRefused()
    {
        IAnalyser custom = new Analyser(new Tokeniser(), new LowercaseFilter(), new UnknownFilter());
        IAnalyser reversing = new Analyser(new Tokeniser(), new ReverseStringFilter());

        Assert.False(((ITermNormaliser)custom).TryNormalise("York", out _));
        Assert.False(((ITermNormaliser)reversing).TryNormalise("York", out _));
    }

    [Fact(DisplayName = "A custom filter or stemmer takes part by implementing ITermNormaliser")]
    public void Pipeline_CustomNormaliser_IsUsed()
    {
        IAnalyser filter = new Analyser(new Tokeniser(), new LowercaseFilter(), new ZedFilter());
        IAnalyser stemmer = new LanguageAnalyser(new Tokeniser(), null, new ZedStemmer());

        Assert.Equal("organisation", Normalise(filter, "Organization"));
        Assert.Equal("organisation", Normalise(stemmer, "Organization"));
    }

    [Theory(DisplayName = "Letters: The start of a word finds its stem for the whole Snowball word list")]
    [InlineData("german", "de")]
    [InlineData("spanish", "es")]
    [InlineData("russian", "ru")]
    [InlineData("greek", "el")]
    public void StartOfWord_MatchesTheStem(string algorithm, string language)
    {
        var normaliser = (ITermNormaliser)AnalyserFactory.Create(language);
        int checkedPrefixes = 0;
        var missed = new List<string>();
        var reference = SnowballReference.Create(algorithm);
        foreach (var (word, listed) in SnowballFixtures.Vectors(algorithm))
        {
            // The Greek analyser folds the word before the stemmer sees it.
            string stem = language == "el" ? reference.Stem(TextFolding.General.Fold(word)) : listed;
            for (int length = 1; length <= word.Length; length++)
            {
                if (!normaliser.TryNormalise(word.AsSpan(0, length), out string start) || start.Length > stem.Length)
                    continue;
                checkedPrefixes++;
                // Spanish replaces the ending -encia with -ente, which half a word cannot know.
                // Greek replaces letters inside a word for six stems, such as "αλων" for "αλώθηκε".
                if (!stem.StartsWith(start, StringComparison.Ordinal) && !(language == "es" && start.EndsWith("enc", StringComparison.Ordinal))
                    && !(language == "el" && stem is "αλων" or "ενων" or "σων" or "υψων" or "σκακ" or "κοκοριτσ"))
                    missed.Add($"{word[..length]}* -> {start}, stem {stem}");
            }
        }

        Assert.True(checkedPrefixes > 100_000, $"Only {checkedPrefixes} beginnings were checked.");
        Assert.True(missed.Count == 0, $"{missed.Count} of {checkedPrefixes}: {string.Join("; ", missed.Take(20))}");
    }

    [Fact(DisplayName = "Letters: Arabic marks, digits, shapes and hamza forms change as the stemmer changes them")]
    public void ArabicLetters_MatchTheStemmer()
    {
        var analyser = AnalyserFactory.Create("ar");
        var stemmer = new ArabicStemmer();
        int changed = 0;
        for (int code = 0x0621; code <= 0xFEFC; code = code == 0x0669 ? 0xFE80 : code + 1)
        {
            // Not letters: the question mark and punctuation that split a word.
            if (!char.IsLetterOrDigit((char)code) && code is not (>= 0x064B and <= 0x0652))
                continue;
            // Letters around it that the stemmer neither removes nor changes.
            string word = "\u0635\u0635\u0635" + (char)code + "\u0635\u0635\u0635";
            string expected = stemmer.Stem(word);
            Assert.Equal(expected, Normalise(analyser, word));
            if (expected != word)
                changed++;
        }

        // 125 shapes, 10 digits, 8 vowel marks, the stretching character and 5 hamza forms.
        Assert.Equal(149, changed);
    }

    private static string Normalise(IAnalyser analyser, string typed)
    {
        var normaliser = Assert.IsAssignableFrom<ITermNormaliser>(analyser);
        Assert.True(normaliser.TryNormalise(typed, out string normalised), $"'{typed}' was refused.");
        return normalised;
    }

    private sealed class UnknownFilter : ISpanTokenFilter
    {
        public void Apply(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, byte[]? payload, ISpanTokenSink sink)
            => sink.Add(text, startOffset, endOffset, type, positionIncrement, payload);

        public ISpanTokenFilter Clone() => this;
    }

    private sealed class ZedFilter : ISpanTokenFilter, ITermNormaliser
    {
        public void Apply(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, byte[]? payload, ISpanTokenSink sink)
            => sink.Add(text.ToString().Replace('z', 's'), startOffset, endOffset, type, positionIncrement, payload);

        public ISpanTokenFilter Clone() => this;

        public bool TryNormalise(ReadOnlySpan<char> input, out string normalised)
        {
            normalised = input.ToString().Replace('z', 's');
            return true;
        }
    }

    private sealed class ZedStemmer : IShareableSpanStemmer, ITermNormaliser
    {
        public int Stem(ReadOnlySpan<char> word, Span<char> output)
        {
            TryNormalise(word, out string normalised);
            normalised.AsSpan(0, Math.Min(5, normalised.Length)).CopyTo(output);
            return Math.Min(5, normalised.Length);
        }

        public bool TryNormalise(ReadOnlySpan<char> input, out string normalised)
        {
            normalised = input.ToString().Replace('z', 's');
            return true;
        }
    }
}
