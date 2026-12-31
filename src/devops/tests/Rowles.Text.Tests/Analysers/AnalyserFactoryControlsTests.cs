using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Stemmers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;
using Rowles.LeanCorpus.Tests.Stemming;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// Issue #123: the factory's language pipelines can keep their tokeniser and stop words while the
/// stemmer is replaced or removed, and each default pipeline has an identity that changes exactly
/// when its output can change.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class AnalyserFactoryControlsTests
{
    private const string FingerprintUpdateVariable = "LEANCORPUS_UPDATE_ANALYSIS_FINGERPRINTS";

    private static readonly string[] SnowballLanguages = ["en", "fr", "de", "es", "it", "pt", "nl", "ru", "ar", "el",
        "cs", "pl", "hu", "ro", "sv", "da", "no", "fi"];

    public static TheoryData<string> Languages() => new(AnalyserFactory.SupportedLanguages.Where(static code => code != "zh"));

    [Fact]
    public void NullStemmer_KeepsTheGermanPipelineWithoutStemming()
    {
        var tokens = Analyse(AnalyserFactory.Create("de", null), "Tomaten und Zwiebeln");

        Assert.Equal(["tomaten", "zwiebeln"], tokens.Select(static token => token.Text));
        Assert.Equal([0, 12], tokens.Select(static token => token.StartOffset));
        Assert.Equal([7, 20], tokens.Select(static token => token.EndOffset));
        // "und" is a German stop word, so "zwiebeln" carries its position gap.
        Assert.Equal([1, 2], tokens.Select(static token => token.PositionIncrement));

        Assert.All(StopWords.German, static word => Assert.Empty(Analyse(AnalyserFactory.Create("de", null), word)));

        Assert.Equal(["tomat", "zwiebel"], Analyse(AnalyserFactory.Create("de"), "Tomaten und Zwiebeln").Select(static token => token.Text));
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void DefaultStemmerOverload_MatchesTheOneArgumentPipeline(string language)
    {
        ISpanStemmer? stemmer = DefaultStemmer(language);
        foreach (var (code, sentence) in Samples(language))
        {
            Assert.NotEmpty(Analyse(AnalyserFactory.Create(code), sentence));
            Assert.Equal(
                Analyse(AnalyserFactory.Create(code), sentence).Select(Describe),
                Analyse(AnalyserFactory.Create(code, stemmer), sentence).Select(Describe));
        }
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void NullStemmer_KeepsTheLanguageTokeniserAndStopWords(string language)
    {
        foreach (var (code, sentence) in Samples(language))
        {
            var unstemmed = Analyse(AnalyserFactory.Create(code, stemmer: null), sentence);
            // These are folded too, and the sentences have their stop words in normal spelling.
            IAnalyser pipeline = code is "el" or "cs" or "pl" or "hu" or "ro"
                ? new Analyser(Tokeniser(code), new LowercaseFilter(), new StopWordFilter(StopWords.ForLanguage(code)), new TextFoldingFilter())
                : new LanguageAnalyser(Tokeniser(code), StopWords.ForLanguage(code), stemmer: null);
            var expected = Analyse(pipeline, sentence);
            Assert.Equal(expected.Select(Describe), unstemmed.Select(Describe));

            if (DefaultStemmer(code) is null)
                Assert.Equal(Analyse(AnalyserFactory.Create(code), sentence).Select(Describe), unstemmed.Select(Describe));
        }
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void CustomShareableStemmer_IsUsedForAnyLanguage(string language)
    {
        string text = string.Join(' ', FingerprintCorpusLines().Where(row => row.Language == language).Select(static row => row.Line));
        string[] expected = [.. Analyse(AnalyserFactory.Create(language, null), text).Select(static token => Reverse(token.Text))];
        Assert.NotEmpty(expected);

        var analyser = AnalyserFactory.Create(language, new ReversingStemmer());
        Assert.Equal(expected, Analyse(analyser, text).Select(static token => token.Text));
        Assert.Equal(expected, Analyse(((IThreadLocalAnalyser)analyser).CreateThreadLocalAnalyser(), text).Select(static token => token.Text));

        static string Reverse(string word) => new([.. word.Reverse()]);
    }

    [Fact]
    public void CustomThreadLocalStemmer_IsClonedPerOwner()
    {
        var stemmer = new CountingStemmer();
        var analyser = (IThreadLocalAnalyser)AnalyserFactory.Create("es", stemmer);
        var owned = analyser.CreateThreadLocalAnalyser();
        Assert.Equal(1, stemmer.Clones);

        Assert.Equal(["gato", "perro"], Analyse(owned, "gato perro").Select(static t => t.Text));
        Assert.Equal(["casa"], Analyse(analyser, "casa").Select(static t => t.Text));

        // Every analysis runs on an owned copy, so the configured instance is never called.
        Assert.Equal(0, stemmer.Calls);
        // One copy did the work of the first owner, another that of the second.
        Assert.Equal([1, 2], AllCopies(stemmer).Select(static copy => copy.Calls).Where(static calls => calls > 0).Order());

        static IEnumerable<CountingStemmer> AllCopies(CountingStemmer of) => of.Copies.SelectMany(static copy => AllCopies(copy).Prepend(copy));
    }

    [Fact]
    public void CustomStemmerWithoutOwnership_IsRejectedOnUse()
    {
        // As with LanguageAnalyser, creation succeeds but analysis needs an ownership contract.
        var analyser = (IThreadLocalAnalyser)AnalyserFactory.Create("it", new UnownedStemmer());

        var analyse = Assert.Throws<InvalidOperationException>(() => Analyse(analyser, "Cane"));
        Assert.Contains(nameof(UnownedStemmer), analyse.Message, StringComparison.Ordinal);
        var copy = Assert.Throws<InvalidOperationException>(() => analyser.CreateThreadLocalAnalyser());
        Assert.Contains(nameof(UnownedStemmer), copy.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    public void NullLanguage_Throws(string? language)
    {
        Assert.Throws<ArgumentNullException>(() => AnalyserFactory.Create(language!, stemmer: null));
        Assert.Throws<ArgumentNullException>(() => AnalyserFactory.GetDefaultAnalysisId(language!));
    }

    [Theory]
    [InlineData("xx")]
    [InlineData("")]
    [InlineData("klingon")]
    public void UnknownLanguage_Throws(string language)
    {
        Assert.Throws<NotSupportedException>(() => AnalyserFactory.Create(language, stemmer: null));
        Assert.Throws<NotSupportedException>(() => AnalyserFactory.GetDefaultAnalysisId(language));
    }

    [Fact]
    public void DefaultIdentities_MatchTheAgreedTable()
    {
        foreach (var code in SnowballLanguages)
            Assert.Equal($"rowles-analysis/{code}/3.2.0", AnalyserFactory.GetDefaultAnalysisId(code));
        // The Rowles line continues the pre-4.0 output eras (ADR050): zh, ja and ko had four, sk one.
        Assert.Equal("rowles-analysis/sk/0.2.0", AnalyserFactory.GetDefaultAnalysisId("sk"));
        foreach (var code in new[] { "ja" })
            Assert.Equal($"rowles-analysis/{code}/0.3.0", AnalyserFactory.GetDefaultAnalysisId(code));
        // Korean splits ideographs from the word before them since 4.5.
        Assert.Equal("rowles-analysis/ko/0.4.0", AnalyserFactory.GetDefaultAnalysisId("ko"));
        // Thai, Lao, Burmese and Khmer joined the factory with lexicon-free pipelines (ADR056).
        foreach (var code in new[] { "th", "lo", "my", "km" })
            Assert.Equal($"rowles-analysis/{code}/0.1.0", AnalyserFactory.GetDefaultAnalysisId(code));

        Assert.Equal(AnalyserFactory.GetDefaultAnalysisId("de"), AnalyserFactory.GetDefaultAnalysisId("de-DE"));
        Assert.Equal(AnalyserFactory.GetDefaultAnalysisId("pt"), AnalyserFactory.GetDefaultAnalysisId("PT-br"));
        var defaults = AnalyserFactory.SupportedLanguages.Where(static code => code != "zh").ToArray();
        Assert.Equal(defaults.Length, defaults.Select(AnalyserFactory.GetDefaultAnalysisId).Distinct().Count());
    }

    [Fact]
    public void DefaultIdentities_MatchTheCommittedManifest()
    {
        var manifest = ReadVersions();
        var languages = manifest.Where(static pair => pair.Value.Kind is null).ToDictionary(static pair => pair.Key, static pair => pair.Value);
        Assert.Equal(AnalyserFactory.SupportedLanguages.Order(StringComparer.Ordinal), languages.Keys.Order(StringComparer.Ordinal));
        // The retired zh default remains in the manifest for historical regression evidence.
        foreach (var (code, entry) in languages.Where(static pair => pair.Key != "zh"))
        {
            Assert.Equal($"rowles-analysis/{code}/{entry.Version}", AnalyserFactory.GetDefaultAnalysisId(code));
            Assert.Equal($"rowles-analysis/{code}/{entry.Version}", AnalysisIdentity.Of(AnalyserFactory.Create(code)));
        }

        // Built-in analysers outside the factory (ADR051) carry identities from the same manifest.
        Assert.Equal(BuiltInAnalysers.Keys.Order(StringComparer.Ordinal), manifest.Where(static pair => pair.Value.Kind == "analyser").Select(static pair => pair.Key).Order(StringComparer.Ordinal));
        foreach (var (code, create) in BuiltInAnalysers)
            Assert.Equal($"rowles-analysis/{code}/{manifest[code].Version}", AnalysisIdentity.Of(create()));

        // Every language that takes a lexicon has a lexicon pipeline, whose identity ends with the lexicon's (ADR056).
        Assert.Equal(LanguageLexicon.SupportedLanguages.Select(static code => code + "-lexicon").Order(StringComparer.Ordinal),
            manifest.Where(static pair => pair.Value.Kind == "lexicon").Select(static pair => pair.Key).Order(StringComparer.Ordinal));
        foreach (var code in LanguageLexicon.SupportedLanguages)
        {
            var lexicon = LexiconFixtures.Fixture(code);
            string expected = $"rowles-analysis/{code}-lexicon/{manifest[code + "-lexicon"].Version}+fixture-{code}";
            Assert.Equal(expected, AnalyserFactory.GetAnalysisId(code, lexicon));
            Assert.Equal(expected, AnalysisIdentity.Of(AnalyserFactory.CreateWithLexicon(code, lexicon)));
        }
    }

    /// <summary>
    /// Guards the identity rule: a default pipeline's output may change only together with its
    /// identity. A mismatch means the output changed; record it with a new identity through
    /// <c>./devops snowball generate --accept-fingerprints</c>.
    /// </summary>
    [Fact]
    public void DefaultPipelineOutput_MatchesItsRecordedFingerprint()
    {
        var actual = AnalyserFactory.SupportedLanguages
            .Select(static code => (Code: code, Fingerprint: Fingerprint(code == "zh" ? LexiconFixtures.HistoricalChineseAnalyser() : AnalyserFactory.Create(code), code)))
            .Concat(BuiltInAnalysers.Select(static pair => (Code: pair.Key, Fingerprint: Fingerprint(pair.Value(), "en"))))
            .Concat(LanguageLexicon.SupportedLanguages.Select(static code =>
                (Code: code + "-lexicon", Fingerprint: Fingerprint(AnalyserFactory.CreateWithLexicon(code, LexiconFixtures.Fixture(code)), code))))
            .ToDictionary(static pair => pair.Code, static pair => pair.Fingerprint, StringComparer.Ordinal);
        if (Environment.GetEnvironmentVariable(FingerprintUpdateVariable) == "1")
        {
            string path = Path.Combine(Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.RepositoryRoot, "artifacts", "snowball", "pending-fingerprints.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(actual, new JsonSerializerOptions { WriteIndented = true }));
            return;
        }

        var manifest = ReadVersions();
        var failures = new List<string>();
        foreach (var (code, fingerprint) in actual)
        {
            var entry = manifest[code];
            if (entry.Fingerprint is null || !string.Equals(entry.FingerprintVersion, entry.Version, StringComparison.Ordinal))
                failures.Add($"{code}: no fingerprint is recorded for {entry.Version}");
            else if (!string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
                failures.Add($"{code}: the default output changed but its identity is still {entry.Version}");
        }

        Assert.True(failures.Count == 0,
            string.Join("; ", failures) + $". Run the text tests with {FingerprintUpdateVariable}=1, then " +
            "'./devops snowball generate --accept-fingerprints' (with --rebaseline or --bump if the identity must change).");
    }

    [Fact]
    public void EnglishDefaults_UsePorter2_AndPorterStaysExplicit()
    {
        // Words that Porter (1980) and Porter2 stem differently; expected values from the Snowball reference.
        var porter2 = SnowballReference.Create("english");
        string[] words = ["generously", "dying", "skies", "news", "cosmos", "communism", "inning", "proceed", "fluently", "gently"];
        var expected = words.Select(porter2.Stem).ToArray();
        var legacy = words.Select(new PorterStemmer().Stem).ToArray();
        Assert.Equal(["gener", "dy", "ski", "new", "cosmo", "commun", "in", "proce", "fluentli", "gentli"], legacy);
        Assert.Equal(["generous", "die", "sky", "news", "cosmos", "communism", "inning", "proceed", "fluentli", "gentl"], expected);

        Assert.Equal(expected, words.Select(new EnglishStemmer().Stem));
        Assert.Equal(expected, Analyse(AnalyserFactory.Create("en"), string.Join(' ', words)).Select(static t => t.Text));
        Assert.Equal(expected, Analyse(new StemmedAnalyser(), string.Join(' ', words)).Select(static t => t.Text));
        Assert.Equal(expected, Analyse(new StemmedAnalyser(keywordMarker: null), string.Join(' ', words)).Select(static t => t.Text));
        Assert.Equal(legacy, Analyse(StemmerAnalyser.Porter(), string.Join(' ', words)).Select(static t => t.Text));
        Assert.Equal(legacy, words.Select(new PorterStemmer().Stem));
    }

    [Fact]
    public void StemmedAnalyser_KeywordMarker_StillBypassesStemming()
    {
        var keywords = new KeywordMarkerFilter(["running"]);
        var tokens = Analyse(new StemmedAnalyser(keywords), "Running runners ran");

        Assert.Equal(["running", SnowballReference.Create("english").Stem("runners"), "ran"], tokens.Select(static t => t.Text));
        Assert.Equal([0, 8, 16], tokens.Select(static t => t.StartOffset));
    }

    [Fact]
    public void GermanContractedPrepositions_AreStopWords()
    {
        Assert.Empty(Analyse(AnalyserFactory.Create("de"), "vom zum beim ans ins aufs"));
        Assert.Empty(Analyse(AnalyserFactory.Create("de", stemmer: null), "Vom zum beim ans ins aufs"));

        var tokens = Analyse(AnalyserFactory.Create("de"), "Suppe vom Kürbis");
        Assert.Equal(["supp", "kurbis"], tokens.Select(static t => t.Text));
        Assert.Equal([0, 10], tokens.Select(static t => t.StartOffset));
        Assert.Equal([5, 16], tokens.Select(static t => t.EndOffset));
        Assert.Equal([1, 2], tokens.Select(static t => t.PositionIncrement));
    }

    [Fact]
    public void OnlyTheGermanStopWordsChanged()
    {
        string[] added = ["ans", "aufs", "ins", "vom"];
        Assert.All(added, word => Assert.Contains(word, StopWords.German));
        Assert.All(added, static word => Assert.Equal(["de"], LanguagesWith(word)));

        static IEnumerable<string> LanguagesWith(string word)
            => AnalyserFactory.SupportedLanguages.Where(code => (StopWords.ForLanguage(code) ?? []).Contains(word)).Order(StringComparer.Ordinal);
    }

    /// <summary>The documented language table must name every language, its default stemmer and identity.</summary>
    [Fact]
    public void DocumentedLanguageTable_MatchesTheFactory()
    {
        string path = Path.Combine(Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.RepositoryRoot,
            "docs", "content", "analysis", "01-analysers.md");
        string page = File.ReadAllText(path, Encoding.UTF8);
        int start = page.IndexOf("<!-- analysis-languages:start -->", StringComparison.Ordinal);
        int end = page.IndexOf("<!-- analysis-languages:end -->", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "01-analysers.md has lost its analysis-languages markers.");

        var rows = page[start..end].Split('\n')
            .Where(static line => line.StartsWith("| `", StringComparison.Ordinal))
            .Select(static line => line.Split('|', StringSplitOptions.TrimEntries))
            .ToDictionary(static cells => cells[1].Trim('`'), static cells => cells, StringComparer.Ordinal);

        Assert.Equal(AnalyserFactory.SupportedLanguages.Order(StringComparer.Ordinal), rows.Keys.Order(StringComparer.Ordinal));
        foreach (var (code, cells) in rows)
        {
            if (code == "zh")
            {
                Assert.Equal("Requires a registered lexicon", cells[4]);
                Assert.Equal("`ChineseWordGraphTokeniser`", cells[2]);
                Assert.Equal("None", cells[3]);
                continue;
            }
            Assert.Equal($"`{AnalyserFactory.GetDefaultAnalysisId(code)}`", cells[4]);
            string expectedStemmer = DefaultStemmer(code)?.GetType().Name ?? "None";
            Assert.True(cells[3].StartsWith(expectedStemmer == "None" ? "None" : $"`{expectedStemmer}`", StringComparison.Ordinal),
                $"{code}: documented stemmer '{cells[3]}', factory uses {expectedStemmer}.");
            Assert.Equal($"`{Tokeniser(code).GetType().Name}`", cells[2]);
        }
    }

    /// <summary>Built-in analysers with an identity outside <see cref="AnalyserFactory"/>, by manifest code.</summary>
    private static readonly Dictionary<string, Func<IAnalyser>> BuiltInAnalysers = new(StringComparer.Ordinal)
    {
        ["standard"] = static () => new StandardAnalyser(),
        ["stemmed-en"] = static () => new StemmedAnalyser(),
    };

    private static string Fingerprint(IAnalyser analyser, string code)
    {
        var builder = new StringBuilder();
        foreach (var text in FingerprintCorpus(code))
        {
            var sink = new MaterialisingTokenSink();
            analyser.Analyse(text, sink);
            foreach (var token in sink.Tokens)
                builder.Append(Describe(token)).Append('\n');
            builder.Append("--\n");
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>
    /// The pinned corpus lines for the language, every stop word, the corpus lines for all languages,
    /// and words from the pinned lists and a seeded generator.
    /// </summary>
    private static IEnumerable<string> FingerprintCorpus(string code)
    {
        var corpus = FingerprintCorpusLines();
        foreach (var (language, line) in corpus)
        {
            if (language == code)
                yield return line;
        }

        yield return string.Join(' ', StopWords.ForLanguage(code) ?? []);
        foreach (var (language, line) in corpus)
        {
            if (language == "*")
                yield return line;
        }

        string? algorithm = SnowballAlgorithm(code);
        if (algorithm is not null && SnowballFixtures.VendoredAlgorithms.Concat(["arabic"]).Contains(algorithm))
        {
            foreach (var chunk in SnowballFixtures.Vectors(algorithm).Select(static pair => pair.Input).Chunk(500))
                yield return string.Join(' ', chunk);
        }

        string alphabet = code switch
        {
            "ru" => "абвгдеёжзийклмнопрстуфхцчшщъыьэюя",
            "ar" => "ءآأؤإئابةتثجحخدذرزسشصضطظعغفقكلمنهوىي",
            "zh" => "的一是不了人我在有他这中大来上国个到说们为子和你地出道也时年",
            "ja" => "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほまみむめもやゆよらりるれろわをんアイウエオカキクケコ日本語",
            "ko" => "가나다라마바사아자차카타파하고노도로모보소오조초코토포호",
            "th" => "กขคงจฉชซญดตถทนบปผพฟมยรลวสหอฮะาิีึืุูเแโใไ่้๊๋็์๑๒",
            "lo" => "ກຂຄງຈສຊຍດຕຖທນບປຜຝພຟມຢຣລວຫອຮະາິີຶືຸູເແໂໃໄ່້໊໋໑໒",
            "my" => "ကခဂဃငစဆဇဈညဋဌဍဎဏတထဒဓနပဖဗဘမယရလဝသဟဠအါာိီုူေဲံ့း္်ျြွှ၁၂",
            "km" => "កខគឃងចឆជឈញដឋឌឍណតថទធនបផពភមយរលវសហឡអាិីឹឺុូួើឿៀេែៃោៅំះ់៌្១២",
            _ => "abcdefghijklmnopqrstuvwxyzàâäçéèêëîïôöùûüßñáíóúãõ'",
        };
        var random = new Random(code.Aggregate(123, static (seed, ch) => unchecked((seed * 31) + ch))); // NOSONAR: deterministic corpus, not security.
        for (int line = 0; line < 50; line++)
        {
            var words = new string[100];
            for (int i = 0; i < words.Length; i++)
                words[i] = new string(Enumerable.Range(0, random.Next(1, 14)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            yield return string.Join(' ', words);
        }
    }

    private static string? SnowballAlgorithm(string code) => code switch
    {
        "en" => "english", "fr" => "french", "de" => "german", "es" => "spanish", "it" => "italian",
        "pt" => "portuguese", "nl" => "dutch", "ru" => "russian", "ar" => "arabic", "el" => "greek",
        "cs" => "czech", "pl" => "polish", "hu" => "hungarian", "ro" => "romanian",
        "sv" => "swedish", "da" => "danish", "no" => "norwegian", "fi" => "finnish",
        _ => null,
    };

    private static string FingerprintCorpusPath => Path.Combine(Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.RepositoryRoot,
        "src", "devops", "tests", "fixtures", "analysis", "fingerprint-corpus.tsv");

    private static (string Language, string Line)[] FingerprintCorpusLines()
        => File.ReadAllText(FingerprintCorpusPath, new UTF8Encoding(false, true)).ReplaceLineEndings("\n")
            .Split('\n')
            .Where(static line => line.Length > 0 && line[0] != '#')
            .Select(static line => line.Split('\t', 2))
            .Select(static cells => (cells[0], cells[1]))
            .ToArray();

    /// <summary>
    /// The recorded fingerprints are only comparable over the corpus they were computed from, so the
    /// manifest pins the corpus by hash and an edit to it cannot pass silently.
    /// </summary>
    [Fact]
    public void FingerprintCorpus_MatchesItsRecordedHash()
    {
        string text = File.ReadAllText(FingerprintCorpusPath, new UTF8Encoding(false, true)).ReplaceLineEndings("\n");
        string actual = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        string path = Path.Combine(Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.RepositoryRoot,
            "src", "core", "Rowles.Text", "Analysis", "Stemmers", "Snowball", "analysis-versions.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.True(document.RootElement.TryGetProperty("fingerprintCorpusSha256", out var recorded), "analysis-versions.json has no fingerprintCorpusSha256.");
        Assert.True(string.Equals(recorded.GetString(), actual, StringComparison.Ordinal),
            $"fingerprint-corpus.tsv changed ({actual}). Run the text tests with {FingerprintUpdateVariable}=1, then " +
            "'./devops snowball generate --accept-fingerprints' with a new identity for every language whose fingerprint changed.");
        Assert.Equal(AnalyserFactory.SupportedLanguages.Order(StringComparer.Ordinal),
            FingerprintCorpusLines().Select(static row => row.Language).Where(static code => code != "*").Distinct().Order(StringComparer.Ordinal));
    }

    private static Dictionary<string, VersionEntry> ReadVersions()
    {
        string path = Path.Combine(Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.RepositoryRoot,
            "src", "core", "Rowles.Text", "Analysis", "Stemmers", "Snowball", "analysis-versions.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var result = new Dictionary<string, VersionEntry>(StringComparer.Ordinal);
        foreach (var language in document.RootElement.GetProperty("languages").EnumerateArray())
        {
            result[language.GetProperty("code").GetString()!] = new VersionEntry(
                language.GetProperty("version").GetString()!,
                language.TryGetProperty("fingerprint", out var fingerprint) ? fingerprint.GetString() : null,
                language.TryGetProperty("fingerprintVersion", out var version) ? version.GetString() : null,
                language.TryGetProperty("kind", out var kind) ? kind.GetString() : null);
        }
        return result;
    }

    // The snapshot has no sentence for the languages whose dictionaries ship in a language pack.
    private static (string Language, string Text)[] Samples(string language)
    {
        var samples = LanguageOutputSnapshotTests.Samples.Where(sample => sample.Language == language)
            .Select(static sample => (sample.Language, sample.Item2)).ToArray();
        if (samples.Length > 0)
            return samples;
        return [(language, language switch
        {
            "th" => "สุนัขจิ้งจอก กระโดด",
            "lo" => "ໝາຈອກ ວ່ອງໄວ",
            "my" => "ကလေးများ ကြည့်",
            "km" => "ក្មេង មើល",
            _ => throw new InvalidOperationException($"No sample sentence for '{language}'."),
        })];
    }

    private static ISpanStemmer? DefaultStemmer(string code) => code switch
    {
        "en" => new EnglishStemmer(),
        "fr" => new FrenchStemmer(),
        "de" => new GermanStemmer(),
        "es" => new SpanishStemmer(),
        "it" => new ItalianStemmer(),
        "pt" => new PortugueseStemmer(),
        "nl" => new DutchStemmer(),
        "ru" => new RussianStemmer(),
        "ar" => new ArabicStemmer(),
        "el" => new GreekStemmer(),
        "cs" => new CzechStemmer(),
        "pl" => new PolishStemmer(),
        "hu" => new HungarianStemmer(),
        "ro" => new RomanianStemmer(),
        "sv" => new SwedishStemmer(),
        "da" => new DanishStemmer(),
        "no" => new NorwegianStemmer(),
        "fi" => new FinnishStemmer(),
        "sk" => new SlovakStemmer(),
        _ => null,
    };

    private static ISpanTokeniser Tokeniser(string code) => code switch
    {
        "zh" => LexiconFixtures.HistoricalChineseTokeniser(),
        "ja" => new JapaneseTokeniser(),
        "ko" => new CJKBigramTokeniser(),
        "th" or "lo" or "my" or "km" => new IcuTokeniser(),
        _ => new Tokeniser(),
    };

    private static List<Token> Analyse(IAnalyser analyser, string text)
    {
        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);
        return sink.Tokens;
    }

    private static string Describe(Token token) => string.Join('\t',
        token.Text,
        token.StartOffset.ToString(CultureInfo.InvariantCulture),
        token.EndOffset.ToString(CultureInfo.InvariantCulture),
        token.PositionIncrement.ToString(CultureInfo.InvariantCulture),
        token.PositionLength.ToString(CultureInfo.InvariantCulture));

    private sealed record VersionEntry(string Version, string? Fingerprint, string? FingerprintVersion, string? Kind);

    private sealed class ReversingStemmer : IShareableSpanStemmer
    {
        public int Stem(ReadOnlySpan<char> word, Span<char> output)
        {
            if (output.Length < word.Length)
                return -1;
            word.CopyTo(output);
            output[..word.Length].Reverse();
            return word.Length;
        }
    }

    private sealed class CountingStemmer : IThreadLocalSpanStemmer
    {
        public int Clones { get; private set; }
        public int Calls { get; private set; }
        public CountingStemmer? LastClone { get; private set; }
        public List<CountingStemmer> Copies { get; } = [];

        public ISpanStemmer CreateThreadLocalStemmer()
        {
            Clones++;
            LastClone = new CountingStemmer();
            Copies.Add(LastClone);
            return LastClone;
        }

        public int Stem(ReadOnlySpan<char> word, Span<char> output)
        {
            Calls++;
            if (output.Length < word.Length)
                return -1;
            word.CopyTo(output);
            return word.Length;
        }
    }

    private sealed class UnownedStemmer : ISpanStemmer
    {
        public int Stem(ReadOnlySpan<char> word, Span<char> output)
        {
            if (output.Length < word.Length)
                return -1;
            word.CopyTo(output);
            return word.Length;
        }
    }
}
