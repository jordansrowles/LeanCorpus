using System.Collections.Concurrent;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Chinese;
using Rowles.LeanCorpus.Japanese;
using Rowles.LeanCorpus.Korean;
using Rowles.LeanCorpus.SouthEastAsian;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Analysis;

/// <summary>
/// Lexicons for the analysis tests, compiled into both Rowles.Text.Tests and the Core tests so both
/// builds of the analysis source see the same inputs (ADR021, ADR056).
/// </summary>
internal static class LexiconFixtures
{
    private static readonly ConcurrentDictionary<string, LanguageLexicon> FixtureLexicons = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, LanguageLexicon> PackLexicons = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte[]> Codecs = new(StringComparer.Ordinal);

    /// <summary>
    /// SHA-256 of the compiled fixture codecs. Both builds of the analysis source, on every platform,
    /// must compile the fixture sources to exactly these bytes.
    /// </summary>
    public const string JapaneseFixtureCodecSha256 = "a4b52e7899fb78a2650884ca7e6b5abc76039b8005a46a09d488d3ca8b485eb2";

    /// <inheritdoc cref="JapaneseFixtureCodecSha256"/>
    public const string KoreanFixtureCodecSha256 = "b52d9389f3ad8f237de69eb41cbdb0bdc3a3ee700952218e16ad0cf1f3bde9ab";

    /// <summary>The languages that take a lexicon.</summary>
    public static readonly string[] Languages = ["zh", "ja", "ko", "th", "lo", "my", "km"];

    /// <summary>The fixture directory, <c>src/devops/tests/fixtures/analysis/lexicons</c>.</summary>
    public static string Root => Path.Combine(RepositoryTemporaryStorage.RepositoryRoot, "src", "devops", "tests", "fixtures", "analysis", "lexicons");

    // Keep the retired 4.x/Text 2.x pipeline only to verify its historical identity and output.
    // Production analysis must supply or register a LanguageLexicon instead.
    public static ChineseLexiconTokeniser HistoricalChineseTokeniser() => new(
        File.ReadLines(Path.Combine(RepositoryTemporaryStorage.RepositoryRoot, "lexicons", "chinese-dict.txt"))
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0 && !line.StartsWith('#')));

    public static IAnalyser HistoricalChineseAnalyser() => new LanguageAnalyser(
        HistoricalChineseTokeniser(), StopWords.Chinese, stemmer: null);

    /// <summary>A small test lexicon, with the identity <c>fixture-&lt;code&gt;</c>.</summary>
    public static LanguageLexicon Fixture(string code) => FixtureLexicons.GetOrAdd(code, static code => code is "ja" or "ko"
        ? LanguageLexicon.FromStream(code, () => new MemoryStream(Codec(code), writable: false), $"fixture-{code}")
        : LanguageLexicon.FromFile(code, Path.Combine(Root, $"{code}.txt"), $"fixture-{code}"));

    /// <summary>The fixture MeCab dictionary for <c>ja</c> or <c>ko</c>, compiled once.</summary>
    public static byte[] Codec(string code) => Codecs.GetOrAdd(code, static code =>
    {
        using var output = new MemoryStream();
        MeCabDictionaryCompiler.Compile(Path.Combine(Root, $"{code}-mecab"), output, CompilerOptions(code));
        return output.ToArray();
    });

    public static MeCabCompilerOptions CompilerOptions(string code) => new()
    {
        Name = $"fixture-{code}",
        Version = "1",
        Decompositions = code == "ko",
    };

    /// <summary>The language pack's lexicon, registered under the pack's identity.</summary>
    public static LanguageLexicon Pack(string code) => PackLexicons.GetOrAdd(code, static code => code switch
    {
        "zh" => LanguageLexicon.FromStream(code, ChineseLexiconPack.Open, ChineseLexiconPack.Identity),
        "ja" => LanguageLexicon.FromStream(code, JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity),
        "ko" => LanguageLexicon.FromStream(code, KoreanLexiconPack.Open, KoreanLexiconPack.Identity),
        _ => LanguageLexicon.FromStream(code, () => SouthEastAsianLexiconPack.Open(code), SouthEastAsianLexiconPack.GetIdentity(code)),
    });

    /// <summary>The built-in analyser of a language. Chinese has none without a lexicon, so it gets its language pack.</summary>
    public static IAnalyser CreateAnalyser(string code) =>
        code == "zh" ? AnalyserFactory.CreateWithLexicon(code, Pack(code)) : AnalyserFactory.Create(code);

    /// <summary>Opens a pack's raw data.</summary>
    public static Stream OpenPack(string code) => code switch
    {
        "zh" => ChineseLexiconPack.Open(),
        "ja" => JapaneseLexiconPack.Open(),
        "ko" => KoreanLexiconPack.Open(),
        _ => SouthEastAsianLexiconPack.Open(code),
    };

    /// <summary>A pack's identity.</summary>
    public static string PackIdentity(string code) => code switch
    {
        "zh" => ChineseLexiconPack.Identity,
        "ja" => JapaneseLexiconPack.Identity,
        "ko" => KoreanLexiconPack.Identity,
        _ => SouthEastAsianLexiconPack.GetIdentity(code),
    };

    /// <summary>
    /// A sentence per language and the tokens the language pack gives for it: text, start and end
    /// offsets. Both libraries must produce exactly these.
    /// </summary>
    public static readonly (string Code, string Text, string[] Tokens)[] PackCases =
    [
        ("zh", "我来到北京清华大学，中华人民共和国成立了。他来到了网易杭研大厦",
            ["来到 1 3", "北京 3 5", "清华大学 5 9", "中华人民共和国 10 17", "成立 17 19", "来到 22 24", "网易 25 27", "杭 27 28", "研 28 29", "大厦 29 31"]),
        ("ja", "私は東京大学の学生です。すもももももももものうち",
            ["東京大学 2 6", "学生 7 9", "すもも 12 15", "もも 16 18", "もも 19 21", "うち 22 24"]),
        ("ko", "가곡역에서 친구를 만났습니다. 한국어 형태소 분석기",
            ["가곡 0 2", "역 2 3", "친구 6 8", "만나 10 12", "습니다 12 15", "한국 17 19", "어 19 20", "형태 21 23", "소 23 24", "분석 25 27", "기 27 28"]),
        ("th", "ภาษาไทยเป็นภาษาราชการของประเทศไทย",
            ["ภาษา 0 4", "ไทย 4 7", "เป็น 7 11", "ภาษา 11 15", "ราชการ 15 21", "ของ 21 24", "ประเทศไทย 24 33"]),
        ("lo", "ພາສາລາວເປັນພາສາລາດຊະການຂອງລາວ",
            ["ພາສາ 0 4", "ລາວ 4 7", "ເປັນ 7 11", "ພາສາ 11 15", "ລາດຊະ 15 20", "ການ 20 23", "ຂອງ 23 26", "ລາວ 26 29"]),
        ("my", "မြန်မာဘာသာစကားသည်မြန်မာနိုင်ငံ၏ရုံးသုံးဘာသာစကားဖြစ်သည်",
            ["မြန်မာဘာသာ 0 10", "စကား 10 14", "သည် 14 17", "မြန်မာနိုင်ငံ 17 30", "ရုံးသုံးဘာသာ 31 43", "စကား 43 47", "ဖြစ်သည် 47 54"]),
        ("km", "ភាសាខ្មែរជាភាសាផ្លូវការនៃប្រទេសកម្ពុជា",
            ["ភាសាខ្មែរ 0 9", "ជា 9 11", "ភាសាផ្លូវការ 11 23", "នៃ 23 25", "ប្រទេស 25 31", "កម្ពុជា 31 38"]),
    ];
}
