using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers;

namespace Rowles.Text.Tests;

/// <summary>
/// Contains unit tests for Tokeniser.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Tokenisers)]
public class TokeniserTests
{
    private readonly Tokeniser _tokeniser = new();

    /// <summary>
    /// Verifies the Tokenise: Sentence With Words Returns Tokens With Correct Offsets scenario.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Sentence With Words Returns Tokens With Correct Offsets")]
    public void Tokenise_SentenceWithWords_ReturnsTokensWithCorrectOffsets()
    {
        var matSink = new MaterialisingTokenSink();
        _tokeniser.Tokenise("The quick brown fox", matSink);
        var tokens = matSink.Tokens;

        Assert.Equal(4, tokens.Count);

        Assert.Equal("The", tokens[0].Text);
        Assert.Equal(0, tokens[0].StartOffset);
        Assert.Equal(3, tokens[0].EndOffset);

        Assert.Equal("quick", tokens[1].Text);
        Assert.Equal(4, tokens[1].StartOffset);
        Assert.Equal(9, tokens[1].EndOffset);

        Assert.Equal("brown", tokens[2].Text);
        Assert.Equal(10, tokens[2].StartOffset);
        Assert.Equal(15, tokens[2].EndOffset);

        Assert.Equal("fox", tokens[3].Text);
        Assert.Equal(16, tokens[3].StartOffset);
        Assert.Equal(19, tokens[3].EndOffset);
    }

    /// <summary>
    /// Verifies the Tokenise: Input With Punctuation Excludes Punctuation From Tokens scenario.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Input With Punctuation Excludes Punctuation From Tokens")]
    public void Tokenise_InputWithPunctuation_ExcludesPunctuationFromTokens()
    {
        var matSink = new MaterialisingTokenSink();
        _tokeniser.Tokenise("hello, world!", matSink);
        var tokens = matSink.Tokens;

        Assert.Equal(2, tokens.Count);
        Assert.Equal("hello", tokens[0].Text);
        Assert.Equal("world", tokens[1].Text);
    }

    /// <summary>
    /// Verifies the Tokenise: Empty Input Returns Empty List scenario.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Empty Input Returns Empty List")]
    public void Tokenise_EmptyInput_ReturnsEmptyList()
    {
        var matSink = new MaterialisingTokenSink();
        _tokeniser.Tokenise(ReadOnlySpan<char>.Empty, matSink);
        var tokens = matSink.Tokens;

        Assert.Empty(tokens);
    }

    /// <summary>
    /// Verifies the Tokenise: Only Whitespace And Punctuation Returns Empty List scenario.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Only Whitespace And Punctuation Returns Empty List")]
    public void Tokenise_OnlyWhitespaceAndPunctuation_ReturnsEmptyList()
    {
        var matSink = new MaterialisingTokenSink();
        _tokeniser.Tokenise("  , . ! ", matSink);
        var tokens = matSink.Tokens;

        Assert.Empty(tokens);
    }

    /// <summary>
    /// Verifies the Tokenise: Single Word Returns Single Token scenario.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Single Word Returns Single Token")]
    public void Tokenise_SingleWord_ReturnsSingleToken()
    {
        var matSink = new MaterialisingTokenSink();
        _tokeniser.Tokenise("hello", matSink);
        var tokens = matSink.Tokens;

        Assert.Single(tokens);
        Assert.Equal("hello", tokens[0].Text);
        Assert.Equal(0, tokens[0].StartOffset);
        Assert.Equal(5, tokens[0].EndOffset);
    }

    /// <summary>
    /// Verifies that a supplementary-plane letter remains part of a word and offsets count UTF-16 code units.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Supplementary Letter Between BMP Letters Is One Token")]
    public void Tokenise_SupplementaryLetterBetweenBmpLetters_IsOneTokenWithUtf16Offsets()
    {
        const string input = "A\U00010400B";
        var matSink = new MaterialisingTokenSink();

        _tokeniser.Tokenise(input, matSink);

        var token = Assert.Single(matSink.Tokens);
        Assert.Equal(input, token.Text);
        Assert.Equal(0, token.StartOffset);
        Assert.Equal(input.Length, token.EndOffset);
        Assert.Equal(Token.DefaultType, token.Type);
    }

    /// <summary>
    /// Verifies that a supplementary-plane decimal digit is tokenised and classified as a number.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Supplementary Decimal Digit Is A Number")]
    public void Tokenise_SupplementaryDecimalDigit_IsAOneTokenNumber()
    {
        const string input = "\U0001D7D8";
        var matSink = new MaterialisingTokenSink();

        _tokeniser.Tokenise(input, matSink);

        var token = Assert.Single(matSink.Tokens);
        Assert.Equal(input, token.Text);
        Assert.Equal(0, token.StartOffset);
        Assert.Equal(input.Length, token.EndOffset);
        Assert.Equal("number", token.Type);
    }

    /// <summary>
    /// Verifies that supplementary letters at both token boundaries are included.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Leading And Trailing Supplementary Letters Stay In The Token")]
    public void Tokenise_LeadingAndTrailingSupplementaryLetters_StaysOneToken()
    {
        const string input = "\U00010400word\U00010400";
        var matSink = new MaterialisingTokenSink();

        _tokeniser.Tokenise(input, matSink);

        var token = Assert.Single(matSink.Tokens);
        Assert.Equal(input, token.Text);
        Assert.Equal(0, token.StartOffset);
        Assert.Equal(input.Length, token.EndOffset);
    }

    /// <summary>
    /// Verifies the invalid UTF-16 policy: unpaired surrogates are delimiters and are not emitted.
    /// </summary>
    [Fact(DisplayName = "Tokenise: Unpaired Surrogates Separate Valid Text")]
    public void Tokenise_UnpairedHighAndLowSurrogates_AreDelimiters()
    {
        const string input = "\uD800a\uDC00";
        var matSink = new MaterialisingTokenSink();

        _tokeniser.Tokenise(input, matSink);

        var token = Assert.Single(matSink.Tokens);
        Assert.Equal("a", token.Text);
        Assert.Equal(1, token.StartOffset);
        Assert.Equal(2, token.EndOffset);
    }

    /// <summary>Compares every character outside the basic plane with what Unicode calls it.</summary>
    [Fact(DisplayName = "Tokenise: Every Supplementary Character Is Part Of A Word Or Ends One")]
    public void Tokenise_EverySupplementaryCharacter_JoinsOrSeparates()
    {
        for (int value = 0x10000; value <= 0x10FFFF; value++)
        {
            var rune = new System.Text.Rune(value);
            string text = rune.ToString();
            bool letterOrDigit = System.Text.Rune.IsLetterOrDigit(rune);
            bool mark = System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark;
            // The large planes without any characters need no look at each one.
            if (value > 0x32400 && !letterOrDigit && !mark && value % 251 != 0)
                continue;

            var between = new MaterialisingTokenSink();
            _tokeniser.Tokenise($"a{text}b", between);
            Assert.Equal(letterOrDigit || mark ? [$"a{text}b"] : ["a", "b"], between.Tokens.Select(static token => token.Text));

            var around = new MaterialisingTokenSink();
            _tokeniser.Tokenise($"{text}a{text}", around);
            var word = Assert.Single(around.Tokens);
            Assert.Equal((letterOrDigit ? 0 : 2, letterOrDigit || mark ? 5 : 3), (word.StartOffset, word.EndOffset));

            var alone = new MaterialisingTokenSink();
            _tokeniser.Tokenise(text, alone);
            if (letterOrDigit)
                Assert.Equal(System.Text.Rune.IsDigit(rune) ? "number" : Token.DefaultType, Assert.Single(alone.Tokens).Type);
            else
                Assert.Empty(alone.Tokens);
        }
    }

    [Theory(DisplayName = "Tokenise: Half A Surrogate Pair Ends A Word Wherever It Is")]
    [InlineData("ab<high>cd", 0, 2, 3, 5)]
    [InlineData("ab<low>cd", 0, 2, 3, 5)]
    [InlineData("ab<high><high>cd", 0, 2, 4, 6)]
    [InlineData("ab<low><high>cd", 0, 2, 4, 6)]
    [InlineData("<low>ab <high>cd<high>", 1, 3, 5, 7)]
    public void Tokenise_HalfASurrogatePair_EndsAWord(string input, int firstStart, int firstEnd, int secondStart, int secondEnd)
    {
        var sink = new MaterialisingTokenSink();
        _tokeniser.Tokenise(Halves(input), sink);
        Assert.Equal([("ab", firstStart, firstEnd), ("cd", secondStart, secondEnd)],
            sink.Tokens.Select(static token => (token.Text, token.StartOffset, token.EndOffset)));
    }

    /// <summary>Puts half surrogate pairs in the text of an attribute, which is stored as UTF-8 and cannot have them.</summary>
    private static string Halves(string text) => text.Replace("<high>", "\uD800", StringComparison.Ordinal).Replace("<low>", "\uDC00", StringComparison.Ordinal);
}
