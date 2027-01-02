using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class OrdinalMapTests
{
    [Fact]
    public void Build_RejectsNullSourcesAndTerms()
    {
        Assert.Throws<ArgumentNullException>("sourceTerms", () => OrdinalMap.Build(null!));
        Assert.Throws<ArgumentNullException>("sourceTerms", () => OrdinalMap.Build([null!]));
        Assert.Throws<ArgumentException>("sourceTerms", () => OrdinalMap.Build([["a", null!]]));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public void Build_ReportsTheFirstDuplicateOrDescendingTerm(string last)
    {
        var error = Assert.Throws<ArgumentException>("sourceTerms",
            () => OrdinalMap.Build([[], ["a", "b", last]]));
        Assert.StartsWith("Source term list 1 is not strictly sorted at ordinal 2.", error.Message);
    }

    [Fact]
    public void Build_MergesSharedTermsAndKeepsLocalOrdinalsAfterSourceChanges()
    {
        string[] first = ["a", "c"];
        var map = OrdinalMap.Build([first, [], ["b", "c"]]);
        first[1] = "d";

        Assert.Equal(["a", "b", "c"], map.Terms);
        Assert.Equal(2, map.GetGlobalOrdinal(0, 1));
        Assert.Equal(1, map.GetGlobalOrdinal(2, 0));
        Assert.Equal(2, map.GetGlobalOrdinal(2, 1));
        Assert.True(map.TryGetGlobalOrdinal(0, "c", out int ordinal));
        Assert.Equal(2, ordinal);
        Assert.False(map.TryGetGlobalOrdinal(1, "c", out _));
    }
}
