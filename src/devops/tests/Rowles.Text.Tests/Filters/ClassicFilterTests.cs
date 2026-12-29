using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

namespace Rowles.Text.Tests.Filters;
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public class ClassicFilterTests
{
    [Fact(DisplayName = "ClassicFilter: plain tokens pass through unchanged")]
    public void PlainTokensPassThroughUnchanged()
    {
        var sink = new MaterialisingTokenSink();
        byte[] payload = [7];

        new ClassicFilter().Apply("quick", 4, 9, "custom", 3, payload, sink);

        Token token = Assert.Single(sink.Tokens);
        Assert.Equal(("quick", 4, 9, "custom", 3, 1), (token.Text, token.StartOffset, token.EndOffset, token.Type, token.PositionIncrement, token.PositionLength));
        Assert.Same(payload, token.Payload);
    }

    [Fact(DisplayName = "ClassicFilter: strips trailing possessive 's")]
    public void StripsTrailingPossessive()
    {
        var filter = new ClassicFilter();
        var sink = new MaterialisingTokenSink();

        filter.Apply("dogs'", 0, 5, "term", 1, null, sink);

        var tokens = sink.Tokens;
        Assert.Single(tokens);
        Assert.Equal("dogs", tokens[0].Text);
    }

    [Fact(DisplayName = "ClassicFilter: strips trailing possessive with right quote")]
    public void StripsTrailingPossessiveWithRightQuote()
    {
        var filter = new ClassicFilter();
        var sink = new MaterialisingTokenSink();

        filter.Apply("O\u2019Reilly\u2019s", 0, 12, "term", 1, null, sink);

        var tokens = sink.Tokens;
        Assert.Single(tokens);
        Assert.Equal("O\u2019Reilly", tokens[0].Text);
    }

    [Fact(DisplayName = "ClassicFilter: removes periods from acronyms")]
    public void RemovesPeriodsFromAcronyms()
    {
        var filter = new ClassicFilter();
        var sink = new MaterialisingTokenSink();

        filter.Apply("U.S.A.", 0, 6, "term", 1, null, sink);

        var tokens = sink.Tokens;
        Assert.Single(tokens);
        Assert.Equal("USA", tokens[0].Text);
    }

    [Fact(DisplayName = "ClassicFilter: strips possessive and periods from acronym with possessive")]
    public void StripsPossessiveAndPeriodsFromAcronymWithPossessive()
    {
        var filter = new ClassicFilter();
        var sink = new MaterialisingTokenSink();

        filter.Apply("I.B.M.'s", 0, 8, "term", 1, null, sink);

        var tokens = sink.Tokens;
        Assert.Single(tokens);
        Assert.Equal("IBM", tokens[0].Text);
    }

    [Fact(DisplayName = "ClassicFilter: does not strip periods from lowercase tokens")]
    public void DoesNotStripPeriodsFromLowercase()
    {
        var filter = new ClassicFilter();
        var sink = new MaterialisingTokenSink();

        filter.Apply("v1.2", 0, 4, "term", 1, null, sink);

        var tokens = sink.Tokens;
        Assert.Single(tokens);
        Assert.Equal("v1.2", tokens[0].Text);
    }

    [Fact(DisplayName = "ClassicFilter: single character token passes through")]
    public void SingleCharacterPassesThrough()
    {
        var sink = new MaterialisingTokenSink();
        byte[] payload = [7];

        new ClassicFilter().Apply("A", 4, 5, "custom", 3, payload, sink);

        Token token = Assert.Single(sink.Tokens);
        Assert.Equal(("A", 4, 5, "custom", 3, 1), (token.Text, token.StartOffset, token.EndOffset, token.Type, token.PositionIncrement, token.PositionLength));
        Assert.Same(payload, token.Payload);
    }

    [Fact(DisplayName = "ClassicFilter: token without special characters passes through unchanged")]
    public void TokenWithoutSpecialCharsPassesThrough()
    {
        var sink = new MaterialisingTokenSink();
        byte[] payload = [7];

        new ClassicFilter().Apply("hello", 4, 9, "custom", 3, payload, sink);

        Token token = Assert.Single(sink.Tokens);
        Assert.Equal(("hello", 4, 9, "custom", 3, 1), (token.Text, token.StartOffset, token.EndOffset, token.Type, token.PositionIncrement, token.PositionLength));
        Assert.Same(payload, token.Payload);
    }
}
