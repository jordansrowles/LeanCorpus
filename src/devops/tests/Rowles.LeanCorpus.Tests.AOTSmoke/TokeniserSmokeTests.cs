using Xunit;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

public class TokeniserSmokeTests
{
    [Fact]
    public void PatternTokeniser_BackslashSPlus()
    {
        var tokeniser = new PatternTokeniser(@"\S+");
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("the quick,brown fox", sink);
        Assert.Equal("the|quick,brown|fox", sink.Words);
    }

    [Fact]
    public void PatternTokeniser_CompiledRegex()
    {
        var regex = new System.Text.RegularExpressions.Regex(@"[^,]+",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            System.TimeSpan.FromSeconds(1));
        var tokeniser = new PatternTokeniser(regex);
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("alpha one,beta,gamma", sink);
        Assert.Equal("alpha one|beta|gamma", sink.Words);
    }

    [Fact]
    public void CJKBigramTokeniser_ProducesBigrams()
    {
        var tokeniser = new CJKBigramTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("\u4F60\u597D\u4E16\u754C", sink);
        Assert.Equal("\u4F60\u597D|\u597D\u4E16|\u4E16\u754C", sink.Words);
    }

    [Fact]
    public void JapaneseTokeniser_UsesLanguageCodec()
    {
        var tokeniser = new JapaneseTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("\u79C1\u306F\u5B66\u751F\u3067\u3059", sink);
        Assert.Equal("\u79C1|\u306F|\u5B66\u751F|\u3067\u3059", sink.Words);
    }

    [Fact]
    public void JapaneseDictionary_ExplicitOwner_UsesLanguageCodec()
    {
        using var dictionary = new JapaneseDictionary(JapaneseTokeniser.DefaultDictionaryPath);
        var tokeniser = new JapaneseTokeniser(dictionary);
        var sink = new CapturingTokenSink();

        tokeniser.Tokenise("\u79C1\u306F\u5B66\u751F\u3067\u3059", sink);
        Assert.Equal("\u79C1|\u306F|\u5B66\u751F|\u3067\u3059", sink.Words);
    }

    [Fact]
    public void EdgeNGramTokeniser_ProducesGrams()
    {
        var tokeniser = new EdgeNGramTokeniser(minGram: 2, maxGram: 4);
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("hello", sink);
        Assert.Equal("he|hel|hell", sink.Words);
    }

    [Fact]
    public void NGramTokeniser_ProducesGrams()
    {
        var tokeniser = new NGramTokeniser(minGram: 2, maxGram: 3);
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("abcd", sink);
        Assert.Equal("ab|abc|bc|bcd|cd", sink.Words);
    }

    [Fact]
    public void WhitespaceTokeniser_SplitsOnWhitespace()
    {
        var tokeniser = new WhitespaceTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise(" a  b c ", sink);
        Assert.Equal("a|b|c", sink.Words);
    }

    [Fact]
    public void LetterTokeniser_SplitsOnNonLetters()
    {
        var tokeniser = new LetterTokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("hello, world!", sink);
        Assert.Equal("hello|world", sink.Words);
    }

    [Fact]
    public void StandardTokeniser_SplitsOnWordBoundaries()
    {
        var tokeniser = new Tokeniser();
        var sink = new CapturingTokenSink();
        tokeniser.Tokenise("Hello, world! This is a test.", sink);
        Assert.Equal("Hello|world|This|is|a|test", sink.Words);
    }
}
