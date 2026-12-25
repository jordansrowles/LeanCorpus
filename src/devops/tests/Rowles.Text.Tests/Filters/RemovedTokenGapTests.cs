using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

namespace Rowles.Text.Tests.Filters;

/// <summary>A filter that removes a token passes its position on to the next token it keeps (ADR043).</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public sealed class RemovedTokenGapTests
{
    public static TheoryData<string> Filters => new() { "type", "keep", "length", "stop" };

    [Theory(DisplayName = "Removed token gap: The next kept token takes the removed positions")]
    [MemberData(nameof(Filters))]
    public void RemovedTokens_LeaveAGap(string name)
    {
        var filter = Create(name);
        var sink = new MaterialisingTokenSink();

        Feed(filter, sink, "alpha", "x", "x", "gamma", "x");
        filter.Finish(sink);
        Assert.Equal([("alpha", 1), ("gamma", 3)], sink.Tokens.Select(static token => (token.Text, token.PositionIncrement)));

        // The trailing removal must not reach the next document.
        sink = new MaterialisingTokenSink();
        Feed(filter, sink, "gamma");
        Assert.Equal(1, Assert.Single(sink.Tokens).PositionIncrement);
    }

    [Theory(DisplayName = "Removed token gap: A clone starts without removed positions")]
    [MemberData(nameof(Filters))]
    public void Clone_StartsFresh(string name)
    {
        var filter = Create(name);
        var sink = new MaterialisingTokenSink();
        Feed(filter, sink, "x");

        Feed(filter.Clone(), sink, "gamma");

        Assert.Equal(1, Assert.Single(sink.Tokens).PositionIncrement);
    }

    [Fact(DisplayName = "Removed token gap: An analyser keeps the gap in every document")]
    public void Analyser_KeepsTheGapInEveryDocument()
    {
        var analyser = new Analyser(new WhitespaceTokeniser(), new LengthFilter(2, 20));
        for (int document = 0; document < 3; document++)
        {
            var sink = new MaterialisingTokenSink();
            analyser.Analyse("alpha x gamma x", sink);
            Assert.Equal([1, 2], sink.Tokens.Select(static token => token.PositionIncrement));
        }
    }

    [Theory(DisplayName = "ClassicFilter: Removing a possessive keeps the periods of a word that is not an acronym")]
    [InlineData("example.com's", "example.com")]
    [InlineData("v1.2's", "v1.2")]
    [InlineData("U.S.A.'s", "USA")]
    [InlineData("3.14", "3.14")]
    [InlineData("example.com", "example.com")]
    [InlineData("v1.2", "v1.2")]
    public void ClassicFilter_KeepsPeriodsOutsideAcronyms(string text, string expected)
    {
        var sink = new MaterialisingTokenSink();

        new ClassicFilter().Apply(text, 0, text.Length, Token.DefaultType, 1, null, sink);

        Assert.Equal(expected, Assert.Single(sink.Tokens).Text);
    }

    private static ISpanTokenFilter Create(string name) => name switch
    {
        "type" => new TypeTokenFilter(["dropped"], keepMatching: false),
        "keep" => new KeepWordFilter(["alpha", "gamma"]),
        "length" => new LengthFilter(2, 20),
        _ => new StopWordFilter(["x"]),
    };

    private static void Feed(ISpanTokenFilter filter, ISpanTokenSink sink, params string[] words)
    {
        foreach (string word in words)
            filter.Apply(word, 0, word.Length, word == "x" ? "dropped" : Token.DefaultType, 1, null, sink);
    }
}
