namespace Rowles.Text.Tests.Stemmers;

/// <summary>Unit tests for <see cref="KStemLexicon"/> and the default member of <see cref="IKStemLexicon"/>.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Stemmers)]
public sealed class IKStemLexiconTests
{
    [Theory(DisplayName = "KStemLexicon: finds stored words in any case")]
    [InlineData("house", true, true)]
    [InlineData("HOUSE", true, false)]
    [InlineData("Running", true, false)]
    [InlineData("running", true, true)]
    [InlineData("houses", false, false)]
    [InlineData("hous", false, false)]
    [InlineData("", false, false)]
    public void Contains_FindsStoredWords(string word, bool found, bool foundPreLowered)
    {
        var lexicon = KStemLexicon.From(["house", " RUNNING ", "", "house"]);

        Assert.Equal(found, lexicon.Contains(word));
        Assert.Equal(found, lexicon.Contains(word.AsSpan()));
        Assert.Equal(foundPreLowered, lexicon.ContainsPreLowered(word));
    }

    [Fact(DisplayName = "KStemLexicon: an empty lexicon contains nothing")]
    public void EmptyLexicon_ContainsNothing()
    {
        var lexicon = KStemLexicon.From([]);

        Assert.False(lexicon.Contains("house"));
        Assert.False(lexicon.Contains("house".AsSpan()));
        Assert.False(lexicon.ContainsPreLowered("house"));
    }

    [Fact(DisplayName = "IKStemLexicon: ContainsPreLowered uses Contains unless overridden")]
    public void ContainsPreLowered_DefaultUsesContains()
    {
        IKStemLexicon lexicon = new OneWordLexicon();

        Assert.True(lexicon.ContainsPreLowered("word"));
        Assert.False(lexicon.ContainsPreLowered("other"));
    }

    private sealed class OneWordLexicon : IKStemLexicon
    {
        public bool Contains(string word) => word == "word";

        public bool Contains(ReadOnlySpan<char> word) => word.SequenceEqual("word");
    }
}
