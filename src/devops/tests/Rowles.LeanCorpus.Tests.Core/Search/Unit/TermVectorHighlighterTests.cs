using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Search.Highlighting;

namespace Rowles.LeanCorpus.Tests.Core.Search.Highlighting;

// -- FieldQuery tests --

[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class FieldQueryTests
{
    [Fact]
    public void Constructor_TermQuery_FlattensSingleTerm()
    {
        var fq = new FieldQuery(new TermQuery("title", "corpus"));

        Assert.True(fq.HasField("title"));
        Assert.Equal(["title"], fq.Fields);
        Assert.Equal(["corpus"], fq.GetTerms("title"));
        Assert.Null(fq.GetPhrasePositions("title", "corpus"));
    }

    [Fact]
    public void GetPhrasePositions_ReturnsNullForNonPhraseTerm()
    {
        var fq = new FieldQuery(new TermQuery("body", "search"));

        Assert.Equal(["search"], fq.GetTerms("body"));
        Assert.Null(fq.GetPhrasePositions("body", "search"));
    }

    [Fact]
    public void GetPhrasePositions_ReturnsPositionsForPhraseTerm()
    {
        var fq = new FieldQuery(new PhraseQuery("title", "hello", "world"));

        Assert.Equal(["title"], fq.Fields);
        Assert.Equal([0], fq.GetPhrasePositions("title", "hello")!.ToArray());
        Assert.Equal([1], fq.GetPhrasePositions("title", "world")!.ToArray());
    }

    [Fact]
    public void HasField_ReturnsFalseForUnknownField()
    {
        var fq = new FieldQuery(new TermQuery("title", "corpus"));

        Assert.True(fq.HasField("title"));
        Assert.False(fq.HasField("body"));
    }

    [Fact]
    public void Fields_EnumeratesAllFields()
    {
        var bq = new BooleanQuery.Builder()
            .Add(new TermQuery("title", "corpus"), Occur.Must)
            .Add(new TermQuery("body", "search"), Occur.Should)
            .Build();

        Assert.Equal(["body", "title"], new FieldQuery(bq).Fields.Order());
    }

    [Fact]
    public void Flatten_BooleanQuery_MustNotExcluded()
    {
        var bq = new BooleanQuery.Builder()
            .Add(new TermQuery("title", "corpus"), Occur.Must)
            .Add(new TermQuery("title", "excluded"), Occur.MustNot)
            .Build();
        var fq = new FieldQuery(bq);

        Assert.Contains("corpus", fq.GetTerms("title"));
        Assert.DoesNotContain("excluded", fq.GetTerms("title"));
    }

    [Fact]
    public void Flatten_DisjunctionMax_UnionOfSubQueries()
    {
        var dmq = new DisjunctionMaxQuery()
            .Add(new TermQuery("title", "corpus"))
            .Add(new TermQuery("title", "search"))
            .Freeze();
        var fq = new FieldQuery(dmq);

        Assert.Equal(["title"], fq.Fields);
        Assert.Equal(["corpus", "search"], fq.GetTerms("title").Order());
    }

    [Fact]
    public void Flatten_ConstantScore_DelegatesToInner()
    {
        var fq = new FieldQuery(new ConstantScoreQuery(new TermQuery("title", "corpus")));

        Assert.Equal(["title"], fq.Fields);
        Assert.Equal(["corpus"], fq.GetTerms("title"));
    }

    [Fact]
    public void Flatten_PrefixQuery_AnyPosition()
    {
        var query = new PrefixQuery("title", "cor");
        var fq = new FieldQuery(query);

        Assert.True(fq.HasField("title"));
        Assert.Contains("cor", fq.GetTerms("title"));
        Assert.Null(fq.GetPhrasePositions("title", "cor"));
    }

    [Fact]
    public void Flatten_FuzzyQuery_AnyPosition()
    {
        var query = new FuzzyQuery("title", "corpus");
        var fq = new FieldQuery(query);

        Assert.True(fq.HasField("title"));
        Assert.Contains("corpus", fq.GetTerms("title"));
        Assert.Null(fq.GetPhrasePositions("title", "corpus"));
    }

    [Fact]
    public void Flatten_WildcardQuery_AnyPosition()
    {
        var query = new WildcardQuery("title", "cor*");
        var fq = new FieldQuery(query);

        Assert.True(fq.HasField("title"));
        Assert.Contains("cor*", fq.GetTerms("title"));
        Assert.Null(fq.GetPhrasePositions("title", "cor*"));
    }

    [Fact]
    public void Flatten_TermInSet_MultipleTermsAtAnyPosition()
    {
        var query = new TermInSetQuery("title", "corpus", "search", "engine");
        var fq = new FieldQuery(query);

        var terms = fq.GetTerms("title");
        Assert.Contains("corpus", terms);
        Assert.Contains("search", terms);
        Assert.Contains("engine", terms);
        Assert.Null(fq.GetPhrasePositions("title", "corpus"));
    }

    [Fact]
    public void Flatten_MultiPhrase_PositionsWithAlternates()
    {
        // Slot 0: "hello" or "hi", Slot 1: "world" or "there"
        var fq = new FieldQuery(new MultiPhraseQuery("title", [["hello", "hi"], ["world", "there"]]));

        Assert.Equal([0], fq.GetPhrasePositions("title", "hello")!.ToArray());
        Assert.Equal([0], fq.GetPhrasePositions("title", "hi")!.ToArray());
        Assert.Equal([1], fq.GetPhrasePositions("title", "world")!.ToArray());
        Assert.Equal([1], fq.GetPhrasePositions("title", "there")!.ToArray());
    }

    [Fact]
    public void Flatten_PhraseAndTermMerge_NullsOutPositions()
    {
        // When the same term appears in both a PhraseQuery and a TermQuery,
        // positions should be nulled out (any position matches).
        var bq = new BooleanQuery.Builder()
            .Add(new PhraseQuery("title", "hello", "world"), Occur.Must)
            .Add(new TermQuery("title", "hello"), Occur.Should)
            .Build();
        var fq = new FieldQuery(bq);

        // "hello" appears in both phrase and term context → positions null
        Assert.Null(fq.GetPhrasePositions("title", "hello"));
        // "world" only appears in phrase context → has positions
        Assert.NotNull(fq.GetPhrasePositions("title", "world"));
        Assert.Contains(1, fq.GetPhrasePositions("title", "world")!);
    }
}

// -- TermVectorHighlighter tests --

[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class TermVectorHighlighterTests
{
    private readonly TermVectorHighlighter _highlighter = new("<b>", "</b>");

    [Fact]
    public void GetBestFragment_HighlightsSingleTerm()
    {
        var termVectors = new List<TermVectorEntry>
        {
            new("hello", 1, [0], StartOffsets: [0], EndOffsets: [5])
        };
        var fq = new FieldQuery(new TermQuery("body", "hello"));

        string result = _highlighter.GetBestFragment("hello world", fq, termVectors);

        Assert.Equal("<b>hello</b> world", result);
    }

    [Fact]
    public void GetBestFragment_HighlightsMultipleTerms()
    {
        var termVectors = new List<TermVectorEntry>
        {
            new("hello", 1, [0], StartOffsets: [0], EndOffsets: [5]),
            new("world", 1, [1], StartOffsets: [6], EndOffsets: [11])
        };
        var bq = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "hello"), Occur.Must)
            .Add(new TermQuery("body", "world"), Occur.Must)
            .Build();
        var fq = new FieldQuery(bq);

        string result = _highlighter.GetBestFragment("hello world", fq, termVectors);

        Assert.Equal("<b>hello</b> <b>world</b>", result);
    }

    [Theory(DisplayName = "Highlighting: A text without a match is shortened, however the match is missing")]
    [InlineData("missing", true)]
    [InlineData("missing", false)]
    [InlineData(null, true)]
    [InlineData("hello", false)]
    public void GetBestFragment_WithoutMatch_IsShortened(string? term, bool hasTermVectors)
    {
        List<TermVectorEntry> termVectors = hasTermVectors ? [new("hello", 1, [0], StartOffsets: [0], EndOffsets: [5])] : [];
        var fieldQuery = new FieldQuery(term is null ? new MatchNoDocsQuery() : new TermQuery("body", term));

        Assert.Equal("hello world", _highlighter.GetBestFragment("hello world", fieldQuery, termVectors, 11));
        Assert.Equal("hello...", _highlighter.GetBestFragment("hello world", fieldQuery, termVectors, 5));
    }

    [Fact]
    public void GetBestFragment_EmptyText_ReturnsEmpty()
    {
        var termVectors = new List<TermVectorEntry>();
        var fq = new FieldQuery(new TermQuery("body", "test"));

        string result = _highlighter.GetBestFragment("", fq, termVectors);

        Assert.Equal("", result);
    }

    [Fact]
    public void GetBestFragment_TermVectorsWithoutOffsets_FallsBack()
    {
        var termVectors = new List<TermVectorEntry>
        {
            new("hello", 1, [0]) // no offsets — triggers fallback
        };
        var fq = new FieldQuery(new TermQuery("body", "hello"));

        // Fallback uses StandardAnalyser to re-analyse and match.
        string result = _highlighter.GetBestFragment("hello world", fq, termVectors);

        Assert.Contains("<b>hello</b>", result);
    }

    [Fact]
    public void GetBestFragment_TruncatesLongText()
    {
        string text = new('x', 500);
        var termVectors = new List<TermVectorEntry>();
        var fq = new FieldQuery(new TermQuery("body", "test"));

        string result = _highlighter.GetBestFragment(text, fq, termVectors, maxSnippetLength: 100);

        Assert.Equal(103, result.Length); // 100 chars + "..."
        Assert.EndsWith("...", result);
    }

    [Fact]
    public void GetBestFragment_AddsEllipsisAtEdges()
    {
        string padding = new('x', 100);
        string text = padding + "hello world" + padding;
        var termVectors = new List<TermVectorEntry>
        {
            new("hello", 1, [0], StartOffsets: [100], EndOffsets: [105])
        };
        var fq = new FieldQuery(new TermQuery("body", "hello"));

        string result = _highlighter.GetBestFragment(text, fq, termVectors, maxSnippetLength: 50);

        Assert.StartsWith("...", result);
        Assert.Contains("<b>hello</b>", result);
        Assert.EndsWith("...", result);
    }

    [Fact]
    public void GetBestFragment_PhraseTerms_FilteredByAdjacency()
    {
        // The first "search" stands alone; the second is followed by "engine".
        var termVectors = new List<TermVectorEntry>
        {
            new("search", 2, [0, 3], StartOffsets: [0, 15], EndOffsets: [6, 21]),
            new("engine", 1, [4], StartOffsets: [22], EndOffsets: [28])
        };
        var fq = new FieldQuery(new PhraseQuery("body", "search", "engine"));

        Assert.Equal(
            "search the web <b>search</b> <b>engine</b>",
            _highlighter.GetBestFragment("search the web search engine", fq, termVectors));
    }

    [Fact]
    public void GetBestFragment_PhraseTermWithoutAdjacency_Dropped()
    {
        // "search engine" as a phrase, but "search" is alone (no adjacent "engine").
        var termVectors = new List<TermVectorEntry>
        {
            new("search", 1, [1], StartOffsets: [4], EndOffsets: [10])
        };
        var fq = new FieldQuery(new PhraseQuery("body", "search", "engine"));

        string result = _highlighter.GetBestFragment("the search was slow", fq, termVectors);

        // No adjacent "engine" term → "search" should be dropped.
        Assert.DoesNotContain("<b>", result);
        Assert.Equal("the search was slow", result);
        Assert.Equal("the search...", _highlighter.GetBestFragment("the search was slow", fq, termVectors, 10));
    }

    [Fact]
    public void GetBestFragment_MultipleMatchesAtIdenticalOffsets_Deduplicates()
    {
        // Two words of the query were indexed for the same piece of text, as synonyms are.
        var termVectors = new List<TermVectorEntry>
        {
            new("car", 1, [1], StartOffsets: [4], EndOffsets: [7]),
            new("motor", 1, [1], StartOffsets: [4], EndOffsets: [7])
        };
        var fq = new FieldQuery(new BooleanQuery.Builder()
            .Add(new TermQuery("body", "car"), Occur.Should)
            .Add(new TermQuery("body", "motor"), Occur.Should)
            .Build());

        Assert.Equal("the <b>car</b> park", _highlighter.GetBestFragment("the car park", fq, termVectors));
    }

    [Fact]
    public void GetBestFragment_SkipsOffsetsOutsideText()
    {
        var termVectors = new List<TermVectorEntry>
        {
            new("hello", 1, [0], StartOffsets: [50], EndOffsets: [55])
        };
        var fq = new FieldQuery(new TermQuery("body", "hello"));

        string result = _highlighter.GetBestFragment("short", fq, termVectors);

        Assert.Equal("short", result);
    }
}
