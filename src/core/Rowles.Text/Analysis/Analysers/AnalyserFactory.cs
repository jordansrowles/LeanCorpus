using Rowles.LeanCorpus.Analysis.Stemmers.Snowball;

namespace Rowles.LeanCorpus.Analysis.Analysers;

/// <summary>
/// Factory for creating language-specific analysers.
/// </summary>
public static partial class AnalyserFactory
{
    /// <summary>
    /// Creates an explicitly disposable Japanese analyser that owns a custom dictionary.
    /// </summary>
    /// <param name="dictionaryPath">Path to a versioned <c>.jlc</c> file.</param>
    /// <returns>An analyser and owner that should be disposed after all its calls complete.</returns>
    public static OwnedJapaneseAnalyser CreateOwnedJapaneseAnalyser(string dictionaryPath)
        => new(dictionaryPath);

    private static readonly Lock LexiconLock = new();
    private static readonly Dictionary<string, LanguageLexicon> Lexicons = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers a lexicon, such as a language pack's data, as the default for its language, so
    /// <see cref="Create(string)"/> and <see cref="GetDefaultAnalysisId"/> use it.
    /// </summary>
    /// <param name="languageCode">A BCP 47 language tag: zh, ja, ko, th, lo, my or km.</param>
    /// <param name="open">Opens the data at most once if loading is needed. Stream ownership transfers to the lexicon.</param>
    /// <param name="identity">The data's identity, such as a language pack's <c>Identity</c>.</param>
    /// <exception cref="ArgumentNullException">Thrown when an argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="identity"/> is invalid.</exception>
    /// <exception cref="NotSupportedException">Thrown when the language does not take a lexicon.</exception>
    /// <exception cref="InvalidDataException">Thrown when the data is malformed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a lexicon with a different identity is already registered.</exception>
    /// <remarks>See <see cref="UseLexicon(LanguageLexicon)"/>.</remarks>
    /// <example>
    /// <code>
    /// // Before creating analysers, with the Rowles.LeanCorpus.Chinese package:
    /// AnalyserFactory.UseLexicon("zh", ChineseLexiconPack.Open, ChineseLexiconPack.Identity);
    /// </code>
    /// </example>
    public static void UseLexicon(string languageCode, Func<Stream> open, string identity)
        => UseLexicon(LanguageLexicon.FromStream(languageCode, open, identity));

    /// <summary>Registers a lexicon as the default for its language.</summary>
    /// <param name="lexicon">The lexicon. Its data is loaded and validated now.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="lexicon"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">Thrown when the data is malformed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a lexicon with a different identity is already registered.</exception>
    /// <remarks>
    /// <para>Register before creating analysers. From then on, <see cref="Create(string)"/> for the
    /// language builds the lexicon's tokeniser and declares
    /// <see cref="GetAnalysisId(string, LanguageLexicon)"/>, which includes the lexicon's identity. An
    /// index that recorded the previous identity refuses the change unless it is accepted or the
    /// field is reindexed. Analysers created earlier keep their pipeline.</para>
    /// <para>A language has one registered lexicon for the life of the process. Registering the
    /// same identity again does nothing; a different identity throws.</para>
    /// </remarks>
    public static void UseLexicon(LanguageLexicon lexicon) => Register(lexicon, loadNow: true);

    /// <summary>
    /// Registers a lexicon as the default for its language, and loads its data only when the language is first used.
    /// </summary>
    /// <param name="lexicon">The lexicon.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="lexicon"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a lexicon with a different identity is already registered.</exception>
    /// <remarks>
    /// <para>For an application that offers many languages and may use few of them, such as a server. Everything else
    /// is as for <see cref="UseLexicon(LanguageLexicon)"/>, which loads the data at once and so reports malformed data
    /// at registration. Here, <see cref="Create(string)"/> for the language reports it.</para>
    /// <para>A lexicon from a file without an explicit identity is opened now, to read or compute its identity.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// AnalyserFactory.UseLexiconOnDemand(LanguageLexicon.FromStream("ja", JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity));
    /// </code>
    /// </example>
    public static void UseLexiconOnDemand(LanguageLexicon lexicon) => Register(lexicon, loadNow: false);

    private static void Register(LanguageLexicon lexicon, bool loadNow)
    {
        ArgumentNullException.ThrowIfNull(lexicon);
        // Identity resolution can itself open and validate a file codec. Neither that work nor
        // data loading may hold the registry lock needed by unrelated analyser creation.
        string identity = lexicon.Identity;
        lock (LexiconLock)
        {
            if (IsLexiconRegistered(lexicon.LanguageCode, identity))
                return;
        }

        if (loadNow)
            lexicon.EnsureLoaded();
        lock (LexiconLock)
        {
            // Another registration may have completed while this candidate was loading.
            if (!IsLexiconRegistered(lexicon.LanguageCode, identity))
                Lexicons.Add(lexicon.LanguageCode, lexicon);
        }
    }

    // Called only while holding LexiconLock. Registered identities are already resolved.
    private static bool IsLexiconRegistered(string languageCode, string identity)
    {
        if (!Lexicons.TryGetValue(languageCode, out var existing))
            return false;
        if (string.Equals(existing.Identity, identity, StringComparison.Ordinal))
            return true;
        throw new InvalidOperationException(
            $"A '{languageCode}' lexicon is already registered ({existing.Identity}); it cannot be replaced by {identity}.");
    }

    /// <summary>Gets the lexicon registered for a language, or <see langword="null"/>.</summary>
    /// <param name="languageCode">A BCP 47 language tag.</param>
    /// <returns>The registered lexicon, or <see langword="null"/> when there is none.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="languageCode"/> is <see langword="null"/>.</exception>
    public static LanguageLexicon? GetLexicon(string languageCode)
    {
        ArgumentNullException.ThrowIfNull(languageCode);
        string tag = languageCode.Split('-')[0].ToLowerInvariant();
        lock (LexiconLock)
            return Lexicons.GetValueOrDefault(tag);
    }

    /// <summary>
    /// Creates the analyser for a language with an explicit lexicon, without registering it.
    /// </summary>
    /// <param name="languageCode">A BCP 47 language tag whose primary subtag matches the lexicon's.</param>
    /// <param name="lexicon">The lexicon.</param>
    /// <returns>An analyser that declares <see cref="GetAnalysisId(string, LanguageLexicon)"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when an argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when the lexicon is for another language.</exception>
    /// <exception cref="InvalidDataException">Thrown when the lexicon data is malformed.</exception>
    /// <remarks>
    /// The pipeline is the language's lexicon tokeniser, lower-casing and the language's stop words,
    /// without stemming.
    /// </remarks>
    public static IAnalyser CreateWithLexicon(string languageCode, LanguageLexicon lexicon)
    {
        var language = ResolveWithLexicon(languageCode, lexicon);
        return new LanguageAnalyser(lexicon.CreateTokeniser(), language.StopWords, stemmer: null, keywordMarker: null, LexiconIdentityOf(language, lexicon));
    }

    /// <summary>Returns the identity of the pipeline <see cref="CreateWithLexicon(string, LanguageLexicon)"/> builds.</summary>
    /// <param name="languageCode">A BCP 47 language tag whose primary subtag matches the lexicon's.</param>
    /// <param name="lexicon">The lexicon.</param>
    /// <returns>
    /// The identity, such as <c>rowles-analysis/zh-lexicon/0.1.0+jieba/67fa2e3+sha256:7197c3211ddd9896</c>:
    /// the lexicon pipeline's identity, then <c>+</c> and the lexicon's identity.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when an argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when the lexicon is for another language.</exception>
    public static string GetAnalysisId(string languageCode, LanguageLexicon lexicon)
        => LexiconIdentityOf(ResolveWithLexicon(languageCode, lexicon), lexicon);

    /// <summary>Clears registered lexicons. Tests only.</summary>
    internal static void ResetLexicons()
    {
        lock (LexiconLock)
            Lexicons.Clear();
    }

    /// <summary>
    /// Creates the default analyser for the specified language.
    /// </summary>
    /// <param name="languageCode">
    /// A BCP 47 language tag. The primary subtag is used; region and script
    /// subtags are stripped (so <c>"pt-BR"</c> resolves to Portuguese,
    /// <c>"zh-Hans"</c> to Chinese, <c>"en-GB"</c> to English).
    /// Supported primary subtags: en, fr, de, es, it, pt, nl, ru, ar, el, cs, pl, hu, ro, sv,
    /// da, no (also nb and nn), fi, sk, zh, ja, ko, th, lo, my, km.
    /// </param>
    /// <returns>A configured analyser for the language.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="languageCode"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">Thrown for unsupported language codes.</exception>
    /// <exception cref="InvalidOperationException">Thrown for Chinese when no lexicon is registered.</exception>
    /// <remarks>
    /// <para>This also creates an analyser of your own, by the name it was given with
    /// <see cref="Register(string, string, Func{IAnalyser})"/>.</para>
    /// <para>Every pipeline tokenises, lower-cases and removes the language's stop words. Nineteen languages
    /// then stem: en, fr, de, es, it, pt, nl, ru, ar, el, cs, pl, hu, ro, sv, da, no and fi use the official Snowball 3.2.0 algorithms
    /// (English is Porter2), and sk uses <see cref="SlovakStemmer"/>. Chinese uses lexicon
    /// segmentation with a required explicit lexicon, Japanese uses dictionary-backed Viterbi segmentation, and Korean keeps Hangul word
    /// runs intact; these three do not stem. Thai, Lao, Burmese and Khmer keep each run of their script
    /// as one token and remove no stop words. For Arabic, upstream hamza normalisation is recommended.</para>
    /// <para>Greek is folded with <see cref="TextFolding.General"/> after lower-casing, so <c>λογος</c> and
    /// <c>ΛΟΓΟΣ</c> find <c>λόγος</c>. Czech, Polish, Hungarian and Romanian are folded after stemming, so <c>mesto</c>
    /// finds <c>město</c>. The Nordic languages are not folded, because <c>å</c>, <c>ä</c> and <c>ø</c> are letters of
    /// their own.</para>
    /// <para>When a lexicon is registered for the language with <see cref="UseLexicon(LanguageLexicon)"/>,
    /// the pipeline uses the lexicon's tokeniser instead (zh, ja, ko, th, lo, my and km), and its
    /// identity includes the lexicon's.</para>
    /// <para>To keep a language's tokeniser and stop words but change or disable stemming, use
    /// <see cref="Create(string, ISpanStemmer?)"/>. <see cref="GetDefaultAnalysisId"/> identifies the
    /// default pipeline, so callers can tell when a reindex is needed.</para>
    /// </remarks>
    public static IAnalyser Create(string languageCode)
    {
        if (FindRegistered(languageCode) is { } registered)
            return registered.CreateIdentified();

        var language = Resolve(languageCode);
        var lexicon = RegisteredLexicon(language.Tag);
        if (lexicon is not null)
            return new LanguageAnalyser(lexicon.CreateTokeniser(), language.StopWords, stemmer: null, keywordMarker: null, LexiconIdentityOf(language, lexicon));

        return new LanguageAnalyser(language.Tokeniser(), language.StopWords, language.DefaultStemmer(), keywordMarker: null, IdentityOf(language), language.Folding, language.FoldStems);
    }

    /// <summary>
    /// Creates the analyser for the specified language with an explicit stemmer, or no stemming.
    /// </summary>
    /// <param name="languageCode">A BCP 47 language tag, resolved as for <see cref="Create(string)"/>.</param>
    /// <param name="stemmer">
    /// The stemmer to apply after stop-word removal, or <see langword="null"/> to disable stemming.
    /// The language's tokeniser, lower-casing, folding and stop words are kept either way.
    /// </param>
    /// <returns>A configured analyser for the language.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="languageCode"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">Thrown for unsupported language codes.</exception>
    /// <exception cref="InvalidOperationException">Thrown for Chinese when no lexicon is registered.</exception>
    /// <remarks>
    /// <para>The supplied stemmer is used as given, for every language. The pipeline takes an owned
    /// copy for each analysis and for <see cref="IThreadLocalAnalyser.CreateThreadLocalAnalyser"/>: an
    /// <see cref="IShareableSpanStemmer"/> is shared and an <see cref="IThreadLocalSpanStemmer"/> is
    /// cloned. Any other stemmer makes analysis throw <see cref="InvalidOperationException"/>, as with
    /// <see cref="LanguageAnalyser"/>, so implement one of those two interfaces.</para>
    /// <para>The result has no built-in analysis identity: <see cref="GetDefaultAnalysisId"/>
    /// describes only the <see cref="Create(string)"/> pipeline, so callers own the identity of a
    /// custom stemmer.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // German tokenisation and stop words, without stemming:
    /// var exact = AnalyserFactory.Create("de", stemmer: null);
    /// </code>
    /// </example>
    public static IAnalyser Create(string languageCode, ISpanStemmer? stemmer)
        => Build(Resolve(languageCode), stemmer);

    /// <summary>
    /// Returns the identity of the default analysis pipeline for a language, such as
    /// <c>rowles-analysis/de/3.2.0</c>.
    /// </summary>
    /// <param name="languageCode">A BCP 47 language tag, resolved as for <see cref="Create(string)"/>.</param>
    /// <returns>
    /// The identity of the <see cref="Create(string)"/> pipeline for the language, or the one a registered analyser was
    /// given.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="languageCode"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">Thrown for unsupported language codes.</exception>
    /// <exception cref="InvalidOperationException">Thrown for Chinese when no lexicon is registered.</exception>
    /// <remarks>
    /// <para>The identity changes exactly when the default pipeline's output can change, so a field
    /// indexed under one identity must be reindexed when the identity changes. The analyser that
    /// <see cref="Create(string)"/> returns reports the same identity through
    /// <see cref="IAnalysisIdentityProvider"/>, and an index records it for every field the analyser
    /// writes and refuses a different one. Compare identities only for equality; they are opaque.</para>
    /// <para>Snowball languages carry the Snowball version at which their output last changed
    /// (<c>3.2.0</c>, with <c>+rN</c> for later LeanCorpus-only changes); other languages carry a
    /// LeanCorpus <c>0.x.y</c> version, numbered after their earlier output eras. Releases before 4.0
    /// reported no identities, and their output matches none of these: 4.0 also keeps position gaps
    /// where stop words are removed. The identity describes only the built-in default pipeline.</para>
    /// </remarks>
    public static string GetDefaultAnalysisId(string languageCode)
    {
        if (FindRegistered(languageCode) is { } registered)
            return registered.AnalysisId;

        var language = Resolve(languageCode);
        var lexicon = RegisteredLexicon(language.Tag);
        if (lexicon is null && language.Tag == "zh")
            throw MissingChineseLexicon();
        return lexicon is null ? IdentityOf(language) : LexiconIdentityOf(language, lexicon);
    }

    private static InvalidOperationException MissingChineseLexicon() => new(
        "Chinese analysis requires an explicit lexicon. Register one with AnalyserFactory.UseLexicon " +
        "or supply one to AnalyserFactory.CreateWithLexicon.");

    private static string IdentityOf(LanguageDefinition language)
        => AnalysisIdentities.Find(language.Tag)
            ?? throw new InvalidOperationException($"No analysis identity is defined for '{language.Tag}'.");

    private static string LexiconIdentityOf(LanguageDefinition language, LanguageLexicon lexicon)
    {
        string pipeline = AnalysisIdentities.Find(language.Tag + "-lexicon")
            ?? throw new InvalidOperationException($"No lexicon analysis identity is defined for '{language.Tag}'.");
        return pipeline + "+" + lexicon.Identity;
    }

    private static LanguageLexicon? RegisteredLexicon(string tag)
    {
        lock (LexiconLock)
            return Lexicons.GetValueOrDefault(tag);
    }

    private static LanguageDefinition ResolveWithLexicon(string languageCode, LanguageLexicon lexicon)
    {
        ArgumentNullException.ThrowIfNull(lexicon);
        var language = Resolve(languageCode);
        if (!string.Equals(language.Tag, lexicon.LanguageCode, StringComparison.Ordinal))
            throw new ArgumentException($"The lexicon is for '{lexicon.LanguageCode}', not '{language.Tag}'.", nameof(lexicon));
        return language;
    }

    private static IAnalyser Build(LanguageDefinition language, ISpanStemmer? stemmer)
    {
        var lexicon = RegisteredLexicon(language.Tag);
        return new LanguageAnalyser(lexicon?.CreateTokeniser() ?? language.Tokeniser(), language.StopWords, stemmer, keywordMarker: null, analysisId: null, language.Folding, language.FoldStems);
    }

    private static LanguageDefinition Resolve(string languageCode)
    {
        ArgumentNullException.ThrowIfNull(languageCode);
        if (FindLanguage(languageCode) is { } language)
            return language;

        throw new NotSupportedException(FindRegistered(languageCode) is null
            ? $"Language '{languageCode}' is not supported. Supported: {string.Join(", ", SupportedLanguages)}. Register an analyser of your own with {nameof(AnalyserFactory)}.{nameof(Register)}."
            : $"'{languageCode}' is a registered analyser, not a language, so its stemmer or lexicon cannot be chosen here. Use {nameof(AnalyserFactory)}.{nameof(Create)}(\"{languageCode}\").");
    }

    /// <summary>Returns the language a tag stands for, or <see langword="null"/> when no built-in language matches.</summary>
    private static LanguageDefinition? FindLanguage(string languageCode)
    {
        // Strip region and script subtags before selecting the analyser.
        var tag = languageCode.Split('-')[0].ToLowerInvariant();

        return tag switch
        {
            "en" => new(tag, static () => new Tokeniser(), StopWords.English, static () => new EnglishStemmer()),
            "fr" => new(tag, static () => new Tokeniser(), StopWords.French, static () => new FrenchStemmer()),
            "de" => new(tag, static () => new Tokeniser(), StopWords.German, static () => new GermanStemmer()),
            "es" => new(tag, static () => new Tokeniser(), StopWords.Spanish, static () => new SpanishStemmer()),
            "it" => new(tag, static () => new Tokeniser(), StopWords.Italian, static () => new ItalianStemmer()),
            "pt" => new(tag, static () => new Tokeniser(), StopWords.Portuguese, static () => new PortugueseStemmer()),
            "nl" => new(tag, static () => new Tokeniser(), StopWords.Dutch, static () => new DutchStemmer()),
            "ru" => new(tag, static () => new Tokeniser(), StopWords.Russian, static () => new RussianStemmer()),
            "ar" => new(tag, static () => new Tokeniser(), StopWords.Arabic, static () => new ArabicStemmer()),
            "zh" => new(tag, static () => throw MissingChineseLexicon(), StopWords.Chinese, static () => null),
            "ja" => new(tag, static () => new JapaneseTokeniser(), StopWords.Japanese, static () => null),
            "ko" => new(tag, static () => new CJKBigramTokeniser(), StopWords.Korean, static () => null),
            "el" => new(tag, static () => new Tokeniser(), StopWords.Greek, static () => new GreekStemmer(), TextFolding.General),
            "cs" => new(tag, static () => new Tokeniser(), StopWords.Czech, static () => new CzechStemmer(), TextFolding.General, FoldStems: true),
            "pl" => new(tag, static () => new Tokeniser(), StopWords.Polish, static () => new PolishStemmer(), TextFolding.General, FoldStems: true),
            "hu" => new(tag, static () => new Tokeniser(), StopWords.Hungarian, static () => new HungarianStemmer(), TextFolding.General, FoldStems: true),
            "ro" => new(tag, static () => new Tokeniser(), StopWords.Romanian, static () => new RomanianStemmer(), TextFolding.General, FoldStems: true),
            "sv" => new(tag, static () => new Tokeniser(), StopWords.Swedish, static () => new SwedishStemmer()),
            "da" => new(tag, static () => new Tokeniser(), StopWords.Danish, static () => new DanishStemmer()),
            "no" or "nb" or "nn" => new("no", static () => new Tokeniser(), StopWords.Norwegian, static () => new NorwegianStemmer()),
            "fi" => new(tag, static () => new Tokeniser(), StopWords.Finnish, static () => new FinnishStemmer()),
            "sk" => new(tag, static () => new Tokeniser(), StopWords.Slovak, static () => new SlovakStemmer()),
            "th" or "lo" or "my" or "km" => new(tag, static () => new IcuTokeniser(), [], static () => null),
            _ => null
        };
    }

    /// <summary>One language's default pipeline parts.</summary>
    private sealed record LanguageDefinition(
        string Tag,
        Func<ISpanTokeniser> Tokeniser,
        IReadOnlyList<string> StopWords,
        Func<ISpanStemmer?> DefaultStemmer,
        TextFolding? Folding = null,
        bool FoldStems = false);

    /// <summary>
    /// Returns all supported BCP 47 primary language subtags.
    /// </summary>
    public static IReadOnlyList<string> SupportedLanguages { get; } =
    [
        "en", "fr", "de", "es", "it", "pt", "nl", "ru", "ar", "zh", "ja", "ko", "sk", "th", "lo", "my", "km", "el",
        "cs", "pl", "hu", "ro", "sv", "da", "no", "fi"
    ];
}
