using Xunit;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Chinese;
using Rowles.LeanCorpus.Japanese;
using Rowles.LeanCorpus.Korean;
using Rowles.LeanCorpus.SouthEastAsian;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

/// <summary>
/// Language packs register and analyse under Native AOT: registration is explicit, with no
/// reflection, and pack data is read from the embedded resources (ADR056).
/// </summary>
public class LanguagePackSmokeTests
{
    [Fact]
    public void ChinesePack_Segments()
        => Assert.Equal(["来到", "北京", "清华大学"],
            Analyse(LanguageLexicon.FromStream("zh", ChineseLexiconPack.Open, ChineseLexiconPack.Identity), "zh", "我来到北京清华大学"));

    [Fact]
    public void JapanesePack_Segments()
        => Assert.Equal(["東京大学", "学生"],
            Analyse(LanguageLexicon.FromStream("ja", JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity), "ja", "私は東京大学の学生です"));

    [Fact]
    public void KoreanPack_Decomposes()
        => Assert.Equal(["가곡", "역", "친구"],
            Analyse(LanguageLexicon.FromStream("ko", KoreanLexiconPack.Open, KoreanLexiconPack.Identity), "ko", "가곡역에서 친구를"));

    [Fact]
    public void SouthEastAsianPack_Segments()
        => Assert.Equal(["ภาษา", "ไทย", "เป็น", "ภาษา", "ราชการ"],
            Analyse(LanguageLexicon.FromStream("th", () => SouthEastAsianLexiconPack.Open("th"), SouthEastAsianLexiconPack.ThaiIdentity), "th", "ภาษาไทยเป็นภาษาราชการ"));

    [Theory]
    [InlineData("lo", "ໝາຈອກທີ່ວ່ອງໄວ", "ໝາຈອກ|ທີ່|ວ່ອງໄວ")]
    [InlineData("my", "ကလေးများကြည့်နေကြသည်", "ကလေး|များ|ကြည့်|နေ|ကြ|သည်")]
    [InlineData("km", "ក្មេងមើលបង្អួច", "ក្មេង|មើល|បង្អួច")]
    public void SouthEastAsianPack_SegmentsItsOtherLanguages(string code, string text, string expected)
        => Assert.Equal(expected, string.Join('|',
            Analyse(LanguageLexicon.FromStream(code, () => SouthEastAsianLexiconPack.Open(code), SouthEastAsianLexiconPack.GetIdentity(code)), code, text)));

    [Fact]
    public void LexiconIdentity_IsPartOfTheAnalysisIdentity()
    {
        var lexicon = LanguageLexicon.FromStream("ko", KoreanLexiconPack.Open, KoreanLexiconPack.Identity);
        Assert.EndsWith("+" + KoreanLexiconPack.Identity, AnalysisIdentity.Of(AnalyserFactory.CreateWithLexicon("ko", lexicon)), StringComparison.Ordinal);
    }

    private static string[] Analyse(LanguageLexicon lexicon, string code, string text)
    {
        var sink = new CollectingTokenSink();
        AnalyserFactory.CreateWithLexicon(code, lexicon).Analyse(text, sink);
        return sink.Tokens.ToArray();
    }

    private sealed class CollectingTokenSink : ISpanTokenSink
    {
        public List<string> Tokens { get; } = [];

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type = Token.DefaultType,
            int positionIncrement = 1, byte[]? payload = null) => Tokens.Add(text.ToString());
    }
}
