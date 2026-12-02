using System.Security.Cryptography;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

namespace Rowles.LeanCorpus.Analysis.Analysers;

/// <summary>
/// Lexicon data for one language's analysis, such as a language pack's embedded dictionary or a
/// compiled UniDic file, together with an identity that changes whenever the data does.
/// </summary>
/// <remarks>
/// <para>The data is loaded once, on first use, and kept for the life of the lexicon. Register a
/// lexicon with <see cref="AnalyserFactory.UseLexicon(LanguageLexicon)"/>, or pass it to
/// <see cref="AnalyserFactory.CreateWithLexicon(string, LanguageLexicon)"/>.</para>
/// <para>File-backed Japanese and Korean codecs keep their mapping open until the lexicon and
/// its analysers become collectible and the storage is finalised. Registered lexicons remain
/// reachable for the process lifetime. This class has no deterministic release operation; use an
/// application-owned <see cref="JapaneseDictionary"/> or <see cref="KoreanDictionary"/> and its
/// tokeniser when the file must be closed at a known point.</para>
/// <para>The first load result, including any exception, is cached. After correcting a file or
/// recovering from a transient I/O failure, create a new lexicon instance to retry.</para>
/// <para>The format follows the language:</para>
/// <list type="table">
///   <item><term><c>zh</c></term><description>A jieba-format dictionary: word, frequency and optional tag per line (<see cref="ChineseWordGraphTokeniser"/>).</description></item>
///   <item><term><c>ja</c></term><description>A lattice codec (<c>.jlc</c>), version 1 or a version 2 codec from <see cref="MeCabDictionaryCompiler"/> (<see cref="JapaneseTokeniser"/>).</description></item>
///   <item><term><c>ko</c></term><description>A version 2 lattice codec compiled from mecab-ko-dic with decompositions (<see cref="KoreanTokeniser"/>).</description></item>
///   <item><term><c>th</c>, <c>lo</c>, <c>my</c>, <c>km</c></term><description>A word list, one word per line (<see cref="ScriptDictionaryTokeniser"/>).</description></item>
/// </list>
/// </remarks>
public sealed class LanguageLexicon
{
    /// <summary>The longest lexicon identity accepted.</summary>
    public const int MaxIdentityLength = 128;

    private readonly Func<Stream>? _open;
    private readonly string? _path;
    private readonly string? _explicitIdentity;
    private readonly Lazy<object> _data;
    private readonly Lazy<string> _identity;

    private LanguageLexicon(string languageCode, Func<Stream>? open, string? path, string? identity)
    {
        LanguageCode = languageCode;
        _open = open;
        _path = path;
        _explicitIdentity = identity;
        _data = new Lazy<object>(Load, LazyThreadSafetyMode.ExecutionAndPublication);
        _identity = new Lazy<string>(ResolveIdentity, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets the language codes that accept a lexicon: zh, ja, ko, th, lo, my and km.</summary>
    public static IReadOnlyList<string> SupportedLanguages { get; } = ["zh", "ja", "ko", "th", "lo", "my", "km"];

    /// <summary>Gets the primary language subtag this lexicon serves, such as <c>zh</c>.</summary>
    public string LanguageCode { get; }

    /// <summary>
    /// Gets the lexicon's identity, such as <c>jieba/67fa2e3+sha256:7197c3211ddd9896</c>. It becomes
    /// part of the analysis identity, so a different lexicon gives a different analysis identity.
    /// </summary>
    public string Identity => _identity.Value;

    /// <summary>
    /// Creates a lexicon whose data is read from a stream, such as a language pack's embedded resource.
    /// </summary>
    /// <param name="languageCode">A BCP 47 language tag; the primary subtag selects the format.</param>
    /// <param name="open">Opens the data. Called once, on first use. Ownership transfers to the lexicon: addressable unmanaged streams are retained; other streams are copied and disposed.</param>
    /// <param name="identity">
    /// The data's identity: 1 to <see cref="MaxIdentityLength"/> characters, without whitespace or
    /// control characters. Change it whenever the data changes.
    /// </param>
    /// <returns>The lexicon.</returns>
    /// <exception cref="ArgumentNullException">Thrown when an argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="identity"/> is invalid.</exception>
    /// <exception cref="NotSupportedException">Thrown when the language does not take a lexicon.</exception>
    /// <example>
    /// <code>
    /// var lexicon = LanguageLexicon.FromStream("zh", ChineseLexiconPack.Open, ChineseLexiconPack.Identity);
    /// </code>
    /// </example>
    public static LanguageLexicon FromStream(string languageCode, Func<Stream> open, string identity)
    {
        ArgumentNullException.ThrowIfNull(open);
        ValidateIdentity(identity, nameof(identity));
        return new LanguageLexicon(Normalise(languageCode), open, path: null, identity);
    }

    /// <summary>Creates a lexicon whose data is read from a file.</summary>
    /// <param name="languageCode">A BCP 47 language tag; the primary subtag selects the format.</param>
    /// <param name="path">Path to the data. It is opened on first use.</param>
    /// <param name="identity">
    /// The data's identity, or <see langword="null"/> to use the identity a version 2 lattice codec
    /// records, or otherwise <c>sha256:</c> and the first 16 hexadecimal digits of the file's SHA-256.
    /// </param>
    /// <returns>The lexicon.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> or <paramref name="identity"/> is invalid.</exception>
    /// <exception cref="NotSupportedException">Thrown when the language does not take a lexicon.</exception>
    /// <example>
    /// <code>
    /// // A UniDic copy compiled once with MeCabDictionaryCompiler:
    /// AnalyserFactory.UseLexicon(LanguageLexicon.FromFile("ja", "/data/unidic-cwj-3.1.0.jlc"));
    /// </code>
    /// </example>
    public static LanguageLexicon FromFile(string languageCode, string path, string? identity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (identity is not null)
            ValidateIdentity(identity, nameof(identity));
        return new LanguageLexicon(Normalise(languageCode), open: null, Path.GetFullPath(path), identity);
    }

    /// <summary>Loads the data now, so a malformed lexicon fails at registration rather than on first use.</summary>
    internal void EnsureLoaded()
    {
        _ = _data.Value;
        _ = _identity.Value;
    }

    /// <summary>Creates the tokeniser this lexicon drives.</summary>
    internal ISpanTokeniser CreateTokeniser() => _data.Value switch
    {
        ChineseWordGraph graph => new ChineseWordGraphTokeniser(graph),
        JapaneseDictionary japanese => new JapaneseTokeniser(japanese),
        KoreanDictionary korean => new KoreanTokeniser(korean),
        ScriptWordList words => new ScriptDictionaryTokeniser(words),
        _ => throw new InvalidOperationException("The lexicon has no tokeniser."),
    };

    internal static string Normalise(string languageCode)
    {
        ArgumentNullException.ThrowIfNull(languageCode);
        string tag = languageCode.Split('-')[0].ToLowerInvariant();
        if (!SupportedLanguages.Contains(tag))
        {
            throw new NotSupportedException(
                $"Language '{languageCode}' does not take a lexicon. Supported: {string.Join(", ", SupportedLanguages)}.");
        }

        return tag;
    }

    internal static void ValidateIdentity(string identity, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(identity, parameterName);
        if (identity.Length is 0 or > MaxIdentityLength)
            throw new ArgumentException($"A lexicon identity must have 1 to {MaxIdentityLength} characters.", parameterName);
        foreach (char character in identity)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
                throw new ArgumentException("A lexicon identity must not contain whitespace or control characters.", parameterName);
        }
    }

    private object Load()
    {
        switch (LanguageCode)
        {
            case "ja":
            case "ko":
            {
                var storage = _path is not null ? LexiconStorage.OpenFile(_path) : LexiconStorage.FromStream(OpenStream());
                var lattice = new LatticeDictionary(storage);
                if (LanguageCode == "ja")
                    return new JapaneseDictionary(lattice);
                return new KoreanDictionary(lattice);
            }

            default:
            {
                using var stream = _path is not null ? LexiconFiles.OpenRead(_path) : OpenStream();
                return LanguageCode == "zh"
                    ? ChineseWordGraph.Load(stream)
                    : ScriptWordList.Load(ScriptOf(LanguageCode), stream);
            }
        }
    }

    private Stream OpenStream()
        => _open!() ?? throw new InvalidOperationException($"The '{LanguageCode}' lexicon's open function returned null.");

    private string ResolveIdentity()
    {
        if (_explicitIdentity is not null)
            return _explicitIdentity;

        string? recorded = _data.Value switch
        {
            JapaneseDictionary japanese => japanese.Identity,
            KoreanDictionary korean => korean.Identity,
            _ => null,
        };
        if (recorded is not null)
        {
            ValidateIdentity(recorded, "identity");
            return recorded;
        }

        using var stream = LexiconFiles.OpenRead(_path!);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream))[..16];
    }

    internal static DictionaryScript ScriptOf(string languageCode) => languageCode switch
    {
        "th" => DictionaryScript.Thai,
        "lo" => DictionaryScript.Lao,
        "my" => DictionaryScript.Myanmar,
        "km" => DictionaryScript.Khmer,
        _ => throw new NotSupportedException($"Language '{languageCode}' has no dictionary script."),
    };
}
