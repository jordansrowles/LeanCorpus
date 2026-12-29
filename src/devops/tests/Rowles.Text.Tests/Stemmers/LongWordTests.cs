namespace Rowles.Text.Tests;

/// <summary>
/// A token can be as long as the text it comes from, so a stemmer must not use stack space for each of its letters.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Stemmers)]
public sealed class LongWordTests
{
    private const int Length = 6_000_000;

    [Fact(DisplayName = "Stemmers: Light English accepts a very long word")]
    public void LightEnglish() => Assert.Equal(Length, new LightEnglishStemmer().Stem(new string('b', Length) + "s").Length);

    [Fact(DisplayName = "Stemmers: KStem accepts a very long word")]
    public void KStem()
    {
        var stemmer = new KStemmer(KStemLexicon.From(["harbour"]));
        foreach (string ending in (string[])["s", "ing", "ization", "ed", "ational"])
            Assert.InRange(stemmer.Stem(new string('b', Length) + ending).Length, Length - 1, Length + ending.Length);
    }

    [Theory(DisplayName = "Stemmers: Porter accepts a very long run of y")]
    [InlineData("ing")]
    [InlineData("ed")]
    [InlineData("ational")]
    public void Porter(string ending)
    {
        var sink = new MaterialisingTokenSink();
        new PorterStemmerFilter().Apply(new string('y', 200_000) + ending, 0, 1, "word", 1, null, sink);
        Assert.Single(sink.Tokens);
    }
}
