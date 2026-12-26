using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.Text.Tests;

/// <summary>
/// Contains unit tests for Porter Stemmer Filter.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public sealed class PorterStemmerFilterTests
{
    private readonly PorterStemmerFilter _filter = new();

    private string Stem(string word)
    {
        var matSink = new MaterialisingTokenSink();
        _filter.Apply(word.AsSpan(), 0, word.Length, Token.DefaultType, 1, null, matSink);
        return matSink.Tokens[0].Text;
    }

    /// <summary>
    /// Verifies the Stem: Classic Porter Test Vectors scenario.
    /// </summary>
    /// <param name="input">The input value for the test case.</param>
    /// <param name="expected">The expected value for the test case.</param>
    [Theory(DisplayName = "Stem: Classic Porter Test Vectors")]
    [InlineData("caresses", "caress")]
    [InlineData("ponies", "poni")]
    [InlineData("cats", "cat")]
    [InlineData("feed", "feed")]
    [InlineData("agreed", "agre")]
    [InlineData("plastered", "plaster")]
    [InlineData("motoring", "motor")]
    [InlineData("sing", "sing")]
    public void Stem_ClassicPorterTestVectors(string input, string expected)
    {
        Assert.Equal(expected, Stem(input));
    }

    /// <summary>
    /// Words for every rule with their stems from the lists Porter publishes with the algorithm. The filter follows the
    /// 1980 paper, so words the author's later program treats differently (-bli and -logi) are not among them.
    /// </summary>
    [Fact(DisplayName = "Stem: Words For Every Rule Match The Author's List")]
    public void Stem_WordsForEveryRule_MatchTheAuthorsList()
    {
        const string List = """
        adoption:adopt allowance:allow anjou:anjou baptism:baptism bled:bled catechism:catech cats:cat cease:ceas
        controlling:control creator:creator defensible:defens dependent:depend divorcement:divorc
        encompassment:encompass excommunicate:excommun failing:fail falling:fall feed:feed forgiveness:forgiv
        freed:freed freeness:freeness fruitfulness:fruit gadshill:gadshil goodness:good greed:greed happy:happi
        hissing:hiss hopeful:hope huntress:huntress hurtless:hurtless ignorant:ignor immoderate:immoder
        impartment:impart imperator:imper impossibility:imposs impression:impress inclination:inclin
        incontinently:incontin incredible:incred indeed:inde inference:infer influence:influenc inheritance:inherit
        iniquity:iniqu innovation:innov intermissive:intermiss invincible:invinc jaded:jade jaundies:jaundi
        judgement:judgement jurement:jurement kindnesses:kind lament:lament learnings:learn lochaber:lochab
        lodging:lodg loneliness:loneli loosely:loos lordliness:lordli lunatic:lunat magic:magic majestically:majest
        manner:manner marvellous:marvel mechanical:mechan medicinal:medicin memorable:memor mention:mention
        monstrousness:monstrous mortal:mortal mortality:mortal nation:nation nativity:nativ naturalize:natur
        needful:need notoriously:notori operative:oper partialize:partial peaceably:peaceabl pendant:pendant
        pension:pension prate:prate prize:prize prizer:prizer rate:rate rational:ration roll:roll shire:shire
        shrive:shrive simplicity:simplic sing:sing sky:sky small:small sting:sting tanned:tan temporizer:tempor
        ties:ti traditional:tradit troubled:troubl vilely:vile woeful:woeful generalizations:gener oscillators:oscil
        """;
        string[] pairs = List.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(103, pairs.Length);
        string stemmed = string.Join(' ', pairs.Select(pair => pair.Split(':')[0]).Select(word => $"{word}:{Stem(word)}"));
        Assert.Equal(string.Join(' ', pairs), stemmed);
    }

    /// <summary>
    /// Verifies the Apply: Short Words Unchanged scenario.
    /// </summary>
    [Fact(DisplayName = "Apply: Short Words Unchanged")]
    public void Apply_ShortWords_Unchanged()
    {
        // Words with 2 or fewer chars should not be stemmed
        foreach (string word in new[] { "a", "s", "an", "as", "is", "us", "ed", "ly", "be", "ss" })
            Assert.Equal(word, Stem(word));
    }

    /// <summary>
    /// Verifies the Apply: Multiple Tokens All Stemmed scenario.
    /// </summary>
    [Fact(DisplayName = "Apply: Multiple Tokens All Stemmed")]
    public void Apply_MultipleTokens_AllStemmed()
    {
        var tokens = new List<Token>
        {
            new("running", 0, 7),
            new("cats", 8, 12),
            new("happily", 13, 20)
        };
        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) _filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);

        Assert.Equal("run", tokens[0].Text);
        Assert.Equal("cat", tokens[1].Text);
        Assert.Equal("happili", tokens[2].Text);
    }

    /// <summary>
    /// Verifies the Apply: Already Stemmed Token Unchanged scenario.
    /// </summary>
    [Fact(DisplayName = "Apply: Already Stemmed Token Unchanged")]
    public void Apply_AlreadyStemmed_TokenUnchanged()
    {
        var token = new Token("run", 0, 3);
        var tokens = new List<Token> { token };
        var matSink = new MaterialisingTokenSink();
        foreach (var t in tokens) _filter.Apply(t.Text.AsSpan(), t.StartOffset, t.EndOffset, t.Type, t.PositionIncrement, t.Payload, matSink);
        tokens.Clear();
        tokens.AddRange(matSink.Tokens);
        // Token should still be "run" — no double-stemming
        Assert.Equal("run", tokens[0].Text);
    }
}
