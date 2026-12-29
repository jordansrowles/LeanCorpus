using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;

namespace Rowles.Text.Tests;

/// <summary>
/// Contains unit tests for Standard Analyser.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public class StandardAnalyserTests
{
    private readonly StandardAnalyser _analyser = new();

    /// <summary>
    /// Verifies the Analyse: All Stop Words Returns Only Non Stop Words scenario.
    /// </summary>
    [Fact(DisplayName = "Analyse: All Stop Words Returns Only Non Stop Words")]
    public void Analyse_AllStopWords_ReturnsOnlyNonStopWords()
    {
        // "to", "be", "or", "not" are all stop words in the extended list; only "live" survives.
        var matSink = new MaterialisingTokenSink();
        _analyser.Analyse("to be or not to live", matSink);
        var result = matSink.Tokens;

        Assert.Single(result);
        Assert.Equal("live", result[0].Text);
    }

    [Fact(DisplayName = "Normalise: Stop words remain available for one-to-one query normalisation")]
    public void TryNormalise_StopWord_ReturnsLowercaseTerm()
    {
        ITermNormaliser normaliser = _analyser;

        Assert.True(normaliser.TryNormalise("THE".AsSpan(), out string result));

        Assert.Equal("the", result);
    }

    [Theory(DisplayName = "Normalise: Inputs that do not map to one complete token are rejected")]
    [InlineData("foo-bar")]
    [InlineData("foo!")]
    [InlineData("")]
    public void TryNormalise_NonSingleTokenInput_ReturnsFalse(string input)
    {
        ITermNormaliser normaliser = _analyser;

        Assert.False(normaliser.TryNormalise(input.AsSpan(), out string result));

        Assert.Equal(string.Empty, result);
    }

    [Fact(DisplayName = "Analyse: Stop-word filtering preserves following UTF-16 token metadata and the removed position")]
    public void Analyse_StopWordFilteringPreservesFollowingTokenMetadata()
    {
        const string input = "THE ÉCHO";
        var sink = new MaterialisingTokenSink();

        _analyser.Analyse(input, sink);

        var token = Assert.Single(sink.Tokens);
        Assert.Equal("écho", token.Text);
        Assert.Equal(4, token.StartOffset);
        Assert.Equal(input.Length, token.EndOffset);
        Assert.Equal(Token.DefaultType, token.Type);
        // The removed leading "THE" keeps its position, so the next token starts at position 2.
        Assert.Equal(2, token.PositionIncrement);
        Assert.Equal(1, token.PositionLength);
        Assert.Null(token.Payload);
    }

    /// <summary>
    /// Verifies the Analyse: Mixed Case With Stop Words Returns Lowercased Non Stop Words scenario.
    /// </summary>
    [Fact(DisplayName = "Analyse: Mixed Case With Stop Words Returns Lowercased Non Stop Words")]
    public void Analyse_MixedCaseWithStopWords_ReturnsLowercasedNonStopWords()
    {
        var matSink = new MaterialisingTokenSink();
        _analyser.Analyse("Running quickly in THE forest", matSink);
        var result = matSink.Tokens;

        Assert.Equal(3, result.Count);
        Assert.Equal("running", result[0].Text);
        Assert.Equal("quickly", result[1].Text);
        Assert.Equal("forest", result[2].Text);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(200)]
    public void Analyse_NonAsciiUppercaseToken_LowercasesRegardlessOfLength(int tokenLength)
    {
        string input = new('É', tokenLength);
        var sink = new MaterialisingTokenSink();

        _analyser.Analyse(input, sink);

        var token = Assert.Single(sink.Tokens);
        Assert.Equal(new string('é', tokenLength), token.Text);
        var filterBuffer = input.ToCharArray();
        new LowercaseFilter().Apply(filterBuffer);
        Assert.Equal(token.Text, new string(filterBuffer));
        Assert.Equal(0, token.StartOffset);
        Assert.Equal(tokenLength, token.EndOffset);
        Assert.Equal(Token.DefaultType, token.Type);
        Assert.Equal(1, token.PositionIncrement);
        Assert.Equal(1, token.PositionLength);
        Assert.Null(token.Payload);
    }

    [Fact(DisplayName = "Analyse: Mixed ASCII and non-ASCII uppercase is lowercased")]
    public void Analyse_MixedAsciiAndNonAsciiUppercase_LowercasesWholeToken()
    {
        const string input = "ASCIIÉUP";
        var sink = new MaterialisingTokenSink();

        _analyser.Analyse(input, sink);

        var token = Assert.Single(sink.Tokens);
        Assert.Equal("asciiéup", token.Text);
        Assert.Equal(0, token.StartOffset);
        Assert.Equal(input.Length, token.EndOffset);
        Assert.Equal(Token.DefaultType, token.Type);
        Assert.Equal(1, token.PositionIncrement);
        Assert.Equal(1, token.PositionLength);
        Assert.Null(token.Payload);
    }

    /// <summary>
    /// Verifies the Analyse: After Returns Token scenario.
    /// </summary>
    [Fact(DisplayName = "Analyse: After Returns Token")]
    public void Analyse_After_ReturnsToken()
    {
        var matSink = new MaterialisingTokenSink();
        _analyser.Analyse("after", matSink);
        var result = matSink.Tokens;

        Assert.Single(result);
        Assert.Equal("after", result[0].Text);
    }

    /// <summary>
    /// Verifies the Analyse: Empty Input Returns Empty List scenario.
    /// </summary>
    [Fact(DisplayName = "Analyse: Empty Input Returns Empty List")]
    public void Analyse_EmptyInput_ReturnsEmptyList()
    {
        var matSink = new MaterialisingTokenSink();
        _analyser.Analyse(ReadOnlySpan<char>.Empty, matSink);
        var result = matSink.Tokens;

        Assert.Empty(result);
    }

    /// <summary>
    /// Verifies the Analyse: Single Non Stop Word Returns Single Lowercased Token scenario.
    /// </summary>
    [Fact(DisplayName = "Analyse: Single Non Stop Word Returns Single Lowercased Token")]
    public void Analyse_SingleNonStopWord_ReturnsSingleLowercasedToken()
    {
        var matSink = new MaterialisingTokenSink();
        _analyser.Analyse("Hello", matSink);
        var result = matSink.Tokens;

        Assert.Single(result);
        Assert.Equal("hello", result[0].Text);
    }
}
