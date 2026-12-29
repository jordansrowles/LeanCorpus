using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.Text.Tests;

/// <summary>
/// Contains unit tests for Stop Word Filter.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public class StopWordFilterTests
{
    private readonly StopWordFilter _filter = new();

    /// <summary>
    /// Verifies the Apply: All Stop Words Returns Empty List scenario.
    /// </summary>
    [Fact(DisplayName = "Apply: All Stop Words Returns Empty List")]
    public void Apply_AllStopWords_ReturnsEmptyList()
    {
        var tokens = new List<Token>
        {
            new("the", 0, 3),
            new("is", 4, 6),
            new("a", 7, 8),
        };

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) _filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Empty(tokens);
    }

    /// <summary>
    /// Verifies the Apply: No Stop Words Returns All Tokens scenario.
    /// </summary>
    [Fact(DisplayName = "Apply: No Stop Words Returns All Tokens")]
    public void Apply_NoStopWords_ReturnsAllTokens()
    {
        var tokens = new List<Token>
        {
            new("quick", 0, 5),
            new("fox", 6, 9),
        };

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) _filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal([("quick", 0, 5), ("fox", 6, 9)], tokens.Select(static token => (token.Text, token.StartOffset, token.EndOffset)));
    }

    /// <summary>
    /// Verifies the Apply: Mixed Tokens Removes Only Stop Words scenario.
    /// </summary>
    [Fact(DisplayName = "Apply: Mixed Tokens Removes Only Stop Words")]
    public void Apply_MixedTokens_RemovesOnlyStopWords()
    {
        var tokens = new List<Token>
        {
            new("the", 0, 3),
            new("quick", 4, 9),
            new("brown", 10, 15),
            new("fox", 16, 19),
        };

        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) _filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal(3, tokens.Count);
        Assert.Equal("quick", tokens[0].Text);
        Assert.Equal("brown", tokens[1].Text);
        Assert.Equal("fox", tokens[2].Text);
    }
}
