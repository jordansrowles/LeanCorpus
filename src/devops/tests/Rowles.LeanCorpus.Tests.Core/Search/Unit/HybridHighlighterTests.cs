using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Search.Highlighting;

namespace Rowles.LeanCorpus.Tests.Core.Search.Highlighting;

[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class HybridHighlighterTests
{
    private readonly HybridHighlighter _hybrid = new("<b>", "</b>");

    [Fact]
    public void GetBestFragment_WithOffsets_DelegatesToTermVectorHighlighter()
    {
        // Only the second "hello" is in the term vector, which the plain highlighter would not know.
        var termVectors = new List<TermVectorEntry>
        {
            new("hello", 1, [1], StartOffsets: [6], EndOffsets: [11])
        };
        var query = new TermQuery("body", "hello");

        Assert.Equal("hello <b>hello</b> world", _hybrid.GetBestFragment("hello hello world", query, termVectors));
        Assert.Equal("<b>hello</b> <b>hello</b> world", _hybrid.GetBestFragment("hello hello world", query));
    }

    [Fact]
    public void GetBestFragment_WithoutOffsets_FallsBackToHighlighter()
    {
        // Term vectors without offsets → Highlighter re-analyses.
        var termVectors = new List<TermVectorEntry>
        {
            new("hello", 1, [0]) // no offsets
        };
        var query = new TermQuery("body", "hello");

        string result = _hybrid.GetBestFragment("hello world", query, termVectors);

        Assert.Contains("<b>hello</b>", result);
    }

    [Fact]
    public void GetBestFragment_NullTermVectors_FallsBackToHighlighter()
    {
        var query = new TermQuery("body", "hello");

        string result = _hybrid.GetBestFragment("hello world", query, termVectors: null);

        Assert.Contains("<b>hello</b>", result);
    }

    [Fact]
    public void GetBestFragment_EmptyTermVectors_FallsBackToHighlighter()
    {
        var termVectors = new List<TermVectorEntry>();
        var query = new TermQuery("body", "hello");

        string result = _hybrid.GetBestFragment("hello world", query, termVectors);

        Assert.Contains("<b>hello</b>", result);
    }

    [Fact]
    public void GetBestFragment_NoMatch_ReturnsTruncatedText()
    {
        var termVectors = new List<TermVectorEntry>
        {
            new("hello", 1, [0], StartOffsets: [0], EndOffsets: [5])
        };
        var query = new TermQuery("body", "missing");

        Assert.Equal("hello world", _hybrid.GetBestFragment("hello world", query, termVectors));
        Assert.Equal("hello...", _hybrid.GetBestFragment("hello world", query, termVectors, 5));
    }

    [Fact]
    public void GetBestFragment_PhraseWithOffsets_HighlightsPhraseTerm()
    {
        // "search" stands alone at the start, and next to "engine" further on.
        var termVectors = new List<TermVectorEntry>
        {
            new("search", 2, [0, 4], StartOffsets: [0, 21], EndOffsets: [6, 27]),
            new("engine", 1, [5], StartOffsets: [28], EndOffsets: [34])
        };
        var query = new PhraseQuery("body", "search", "engine");

        string result = _hybrid.GetBestFragment(
            "search this is about search engine technology", query, termVectors);

        Assert.Equal("search this is about <b>search</b> <b>engine</b> technology", result);
    }
}
