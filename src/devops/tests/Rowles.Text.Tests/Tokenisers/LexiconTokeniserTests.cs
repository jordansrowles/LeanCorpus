using System.Text;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// The Chinese maximum-probability tokeniser and the script dictionary tokeniser used by the
/// language packs (ADR056).
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Tokenisers)]
public sealed class LexiconTokeniserTests
{
    [Fact]
    public void ChineseWordGraph_PrefersTheMostProbablePath_OverTheLongestMatch()
    {
        var words = new Dictionary<string, long>
        {
            ["研究"] = 100, ["研究生"] = 5, ["生命"] = 100, ["命"] = 1, ["起源"] = 100,
        };
        var graph = new ChineseWordGraphTokeniser(words);
        var longest = new ChineseLexiconTokeniser(words.Keys);

        Assert.Equal(["研究", "生命", "起源"], Texts(graph, "研究生命起源"));
        Assert.Equal(["研究生", "命", "起源"], Texts(longest, "研究生命起源"));
    }

    [Fact]
    public void ChineseWordGraph_ReadsJiebaFormat()
    {
        var tokeniser = ChineseWordGraphTokeniser.FromFile(Path.Combine(LexiconFixtures.Root, "zh.txt"));

        Assert.Equal(["敏捷", "的", "狐狸", "跳过", "了", "懒惰", "的", "狗"], Texts(tokeniser, "敏捷的狐狸跳过了懒惰的狗"));
        // A word with frequency 0 is not a word; a word without a frequency counts once.
        Assert.Equal(["零", "频", "词"], Texts(tokeniser, "零频词"));
        Assert.Equal(["没有频率"], Texts(tokeniser, "没有频率"));
    }

    [Fact]
    public void ChineseWordGraph_KeepsUnknownCharactersAndOtherScripts()
    {
        var tokeniser = new ChineseWordGraphTokeniser(new Dictionary<string, long> { ["手机"] = 10, ["狗"] = 5 });
        var tokens = Tokens(tokeniser, "iPhone手机 2024年，狗猫\U00020000");

        Assert.Equal(["iPhone", "手机", "2024", "年", "狗", "猫", "\U00020000"], tokens.Select(static token => token.Text));
        Assert.Equal([0, 6, 9, 13, 15, 16, 17], tokens.Select(static token => token.StartOffset));
        Assert.Equal(19, tokens[^1].EndOffset);
        Assert.Equal(ChineseWordGraphTokeniser.CjkType, tokens[1].Type);
    }

    [Fact]
    public void ChineseWordGraph_RejectsMalformedInput()
    {
        Assert.Throws<ArgumentException>(() => new ChineseWordGraphTokeniser(new Dictionary<string, long>()));
        Assert.Throws<ArgumentException>(() => new ChineseWordGraphTokeniser(new Dictionary<string, long> { ["狗"] = -1 }));
        using var bad = new MemoryStream(Encoding.UTF8.GetBytes("狗 many\n"));
        Assert.Throws<InvalidDataException>(() => ChineseWordGraphTokeniser.FromStream(bad));
    }

    [Fact]
    public void ScriptDictionary_UsesTheFewestWords_AndMergesUnknownText()
    {
        var tokeniser = ScriptDictionaryTokeniser.FromFile(DictionaryScript.Thai, Path.Combine(LexiconFixtures.Root, "th.txt"));

        Assert.Equal(["สุนัขจิ้งจอก", "ที่", "ว่องไว"], Texts(tokeniser, "สุนัขจิ้งจอกที่ว่องไว"));
        Assert.Equal(["กขค", "ภาษา"], Texts(tokeniser, "กขคภาษา"));
        Assert.Equal(["๑๒๓"], Texts(tokeniser, "๑๒๓"));
        // Thai punctuation separates runs, and other scripts use word boundaries.
        Assert.Equal(["ภาษา", "ไทย"], Texts(tokeniser, "ภาษา๚ไทย"));
        var mixed = Tokens(tokeniser, "Hello ภาษาไทย world");
        Assert.Equal(["Hello", "ภาษา", "ไทย", "world"], mixed.Select(static token => token.Text));
        Assert.Equal(ThaiTokeniser.ThaiType, mixed[1].Type);
        Assert.NotEqual(ThaiTokeniser.ThaiType, mixed[0].Type);
        // The longest first word is not always on the path with the fewest: กขค+ง+จ against กข+คงจ.
        var words = new ScriptDictionaryTokeniser(DictionaryScript.Thai, ["กขค", "กข", "ง", "จ", "คงจ"]);
        Assert.Equal(["กข", "คงจ"], Texts(words, "กขคงจ"));
    }

    [Fact]
    public void ScriptDictionary_NeverSplitsAGraphemeCluster()
    {
        // ดู ends with a combining vowel; an unknown cluster keeps its marks.
        var thai = new ScriptDictionaryTokeniser(DictionaryScript.Thai, ["ดู", "ก"]);
        Assert.Equal(["ดู", "กี่"], Texts(thai, "ดูกี่"));

        // A word may not end before a virama, or start after one (Burmese stacked consonants).
        var burmese = new ScriptDictionaryTokeniser(DictionaryScript.Myanmar, ["ဗုဒ", "ဓ"]);
        Assert.Equal(["ဗုဒ္ဓ"], Texts(burmese, "ဗုဒ္ဓ"));

        // Likewise for the Khmer coeng.
        var khmer = new ScriptDictionaryTokeniser(DictionaryScript.Khmer, ["កញ", "ជ្រោង"]);
        Assert.Equal(["កញ្ជ្រោង"], Texts(khmer, "កញ្ជ្រោង"));
    }

    [Theory]
    [InlineData("th", DictionaryScript.Thai, "สุนัขจิ้งจอกที่ว่องไว", "สุนัขจิ้งจอก|ที่|ว่องไว", "thai")]
    [InlineData("lo", DictionaryScript.Lao, "ໝາຈອກທີ່ວ່ອງໄວ", "ໝາຈອກ|ທີ່|ວ່ອງໄວ", "lao")]
    [InlineData("my", DictionaryScript.Myanmar, "ကလေးများကြည့်နေကြသည်", "ကလေး|များ|ကြည့်|နေ|ကြ|သည်", "myanmar")]
    [InlineData("km", DictionaryScript.Khmer, "ក្មេងមើលបង្អួច", "ក្មេង|មើល|បង្អួច", "khmer")]
    public void ScriptDictionary_SegmentsEachScript(string code, DictionaryScript script, string text, string expected, string type)
    {
        var tokeniser = ScriptDictionaryTokeniser.FromFile(script, Path.Combine(LexiconFixtures.Root, $"{code}.txt"));
        var tokens = Tokens(tokeniser, text);

        Assert.Equal(expected.Split('|'), tokens.Select(static token => token.Text));
        Assert.All(tokens, token => Assert.Equal(type, token.Type));
        Assert.Equal(type, ScriptDictionaryTokeniser.GetTokenType(script));
        Assert.Equal(script, tokeniser.Script);
    }

    [Fact]
    public void ScriptDictionary_OnlySegmentsItsOwnScript()
    {
        var lao = new ScriptDictionaryTokeniser(DictionaryScript.Lao, ["ໝາ"]);

        // Thai text is another script here, so it is one word-boundary token.
        Assert.Equal(["ภาษาไทย", "ໝາ"], Texts(lao, "ภาษาไทย ໝາ"));
        // Not even when its dictionary has Thai words.
        lao = new ScriptDictionaryTokeniser(DictionaryScript.Lao, ["ໝາ", "ภาษา", "ไทย"]);
        var tokens = Tokens(lao, "ภาษาไทย ໝາ");
        Assert.Equal(["ภาษาไทย", "ໝາ"], tokens.Select(static token => token.Text));
        Assert.Equal([false, true], tokens.Select(static token => token.Type == ScriptDictionaryTokeniser.GetTokenType(DictionaryScript.Lao)));
        Assert.Throws<ArgumentException>(() => new ScriptDictionaryTokeniser(DictionaryScript.Lao, [" "]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScriptDictionaryTokeniser((DictionaryScript)42, ["a"]));
    }

    private static List<Token> Tokens(ISpanTokeniser tokeniser, string text)
    {
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise(text, sink);
        return sink.Tokens;
    }

    private static string[] Texts(ISpanTokeniser tokeniser, string text)
        => Tokens(tokeniser, text).Select(static token => token.Text).ToArray();
}
