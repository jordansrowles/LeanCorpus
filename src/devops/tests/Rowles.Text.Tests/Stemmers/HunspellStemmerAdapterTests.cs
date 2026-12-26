namespace Rowles.Text.Tests.Stemmers;

/// <summary>Unit tests for <see cref="HunspellStemmerAdapter"/>.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Stemmers)]
public sealed class HunspellStemmerAdapterTests
{
    [Fact(DisplayName = "HunspellStemmerAdapter: Constructor throws on null dictionary")]
    public void Constructor_NullDictionary_Throws()
    {
        var exception = Assert.Throws<ArgumentNullException>(() =>
            new HunspellStemmerAdapter(null!));
        Assert.Contains("dictionary", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory(DisplayName = "Hunspell: A stem that is longer than its word is indexed")]
    [InlineData("parlo", "parlare")]
    [InlineData("parla", "parlare")]
    [InlineData("parlare", "parlare")]
    [InlineData("casa", "casa")]
    public void LongerStem_IsIndexed(string word, string expected)
    {
        // An Italian verb is listed with its infinitive, which is longer than most of its forms.
        var dictionary = HunspellDictionary.Parse("SFX A Y 2\nSFX A are o are\nSFX A are a are\n", "2\nparlare/A\ncasa\n");
        var sink = new MaterialisingTokenSink();
        StemmerAnalyser.Hunspell(dictionary).Analyse(word, sink);

        Assert.Equal(expected, Assert.Single(sink.Tokens).Text);
    }

    [Fact(DisplayName = "HunspellStemmerAdapter: Type is internal sealed class")]
    public void Type_IsInternalSealed()
    {
        var type = typeof(HunspellStemmerAdapter);
        Assert.True(type.IsSealed);
        Assert.False(type.IsPublic);
    }
}
