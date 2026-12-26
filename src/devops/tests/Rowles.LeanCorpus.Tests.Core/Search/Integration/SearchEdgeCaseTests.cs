using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Tests for edge cases and correctness gaps across query types:
/// ConstantScoreQuery wrapping, DisjunctionMaxQuery with deletes,
/// SpanNearQuery out-of-order, WildcardQuery leading wildcard,
/// RegexpQuery complex patterns, FunctionScoreQuery missing numeric field.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SearchEdgeCaseTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public SearchEdgeCaseTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    #region ConstantScoreQuery — wrapping various inner queries

    [Fact(DisplayName = "Constant Score Query: Wrapping Boolean Query All Matches Have Same Score")]
    public void ConstantScoreQuery_WrappingBooleanQuery_AllMatchesHaveSameScore()
    {
        using var index = SearchIndex.OfTexts("alpha beta", "alpha gamma", "gamma delta", "beta gamma");
        var either = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "alpha"), Occur.Should)
            .Add(new TermQuery("body", "beta"), Occur.Should)
            .Build();

        var results = index.Search(new ConstantScoreQuery(either, 7.5f));

        results.AssertDocuments(0, 1, 3);
        Assert.All(results.ScoreDocs, static hit => Assert.Equal(7.5f, hit.Score));
    }

    [Fact(DisplayName = "Constant Score Query: Wrapping Range Query All Matches Have Same Score")]
    public void ConstantScoreQuery_WrappingRangeQuery_AllMatchesHaveSameScore()
    {
        using var index = SearchIndex.Of([.. Enumerable.Range(0, 5).Select(static i => SearchIndex.Document(new NumericField("price", i * 10)))]);

        var results = index.Search(new ConstantScoreQuery(new RangeQuery("price", 15, 35), 3.0f));

        results.AssertDocuments(2, 3);
        Assert.All(results.ScoreDocs, static hit => Assert.Equal(3.0f, hit.Score));
    }

    [Fact(DisplayName = "Constant Score Query: Finds Nothing Where Its Query Finds Nothing")]
    public void ConstantScoreQuery_WrappingZeroResultQuery_ReturnsEmpty()
    {
        using var index = SearchIndex.OfTexts("hello");

        index.AssertFinds(new ConstantScoreQuery(new TermQuery("body", "hello"), 10f), 0);
        index.AssertFinds(new ConstantScoreQuery(new TermQuery("body", "nonexistent"), 10f));
    }

    #endregion

    #region DisjunctionMaxQuery — with deleted documents

    [Fact(DisplayName = "Disjunction Max Query: Deleted Docs Excluded From Results")]
    public void DisjunctionMaxQuery_DeletedDocs_ExcludedFromResults()
    {
        var dir = new MMapDirectory(SubDir("dmq_deleted"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var doc0 = new LeanDocument();
        doc0.Add(new TextField("title", "corpus search"));
        writer.AddDocument(doc0);

        var doc1 = new LeanDocument();
        doc1.Add(new TextField("title", "corpus indexing"));
        writer.AddDocument(doc1);

        var doc2 = new LeanDocument();
        doc2.Add(new TextField("title", "other topic"));
        writer.AddDocument(doc2);

        writer.Commit();

        // Delete doc 1
        writer.DeleteDocuments(new TermQuery("title", "indexing"));
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var dmq = new DisjunctionMaxQuery(0.0f);
        dmq.Add(new TermQuery("title", "corpus"));

        var results = searcher.Search(dmq, 10, TestContext.Current.CancellationToken);
        _output.WriteLine($"DisjunctionMaxQuery after delete → {results.TotalHits} hits");
        var docIds = results.ScoreDocs.Select(sd => sd.DocId).ToHashSet();
        _output.WriteLine($"  DocIds: [{string.Join(", ", docIds)}]");

        Assert.Equal(1, results.TotalHits);
        Assert.DoesNotContain(1, docIds);
    }

    #endregion

    #region SpanNearQuery — out-of-order matching

    [Fact(DisplayName = "Span Near Query: In Order False Matches Reversed Terms")]
    public void SpanNearQuery_InOrderFalse_MatchesReversedTerms()
    {
        using var index = SearchIndex.OfTexts("the brown quick fox", "quick then brown", "brown one two three four quick", "quick fox");

        index.AssertFinds(new SpanNearQuery(
            [new SpanTermQuery("body", "quick"), new SpanTermQuery("body", "brown")],
            slop: 2, inOrder: false), 0, 1);
    }

    [Fact(DisplayName = "Span Near Query: In Order True Does Not Match Reversed Terms")]
    public void SpanNearQuery_InOrderTrue_DoesNotMatchReversedTerms()
    {
        using var index = SearchIndex.OfTexts("the brown quick fox", "quick then brown", "quick one two three four brown", "quick fox");

        index.AssertFinds(new SpanNearQuery(
            [new SpanTermQuery("body", "quick"), new SpanTermQuery("body", "brown")],
            slop: 2, inOrder: true), 1);
    }

    #endregion

    #region WildcardQuery — leading wildcard

    [Fact(DisplayName = "Wildcard Query: Leading Wildcard Matches Suffix")]
    public void WildcardQuery_LeadingWildcard_MatchesSuffix()
    {
        using var index = SearchIndex.OfTexts("running", "swimming", "coding", "planning", "testing", "planningly");

        index.AssertFinds(new WildcardQuery("body", "*ning"), 0, 3);
        index.AssertFinds(new WildcardQuery("body", "*xyz"));
    }

    #endregion

    #region RegexpQuery — complex patterns

    [Fact(DisplayName = "Regexp Query: Character Class Matches Vowel Only Terms")]
    public void RegexpQuery_CharacterClass_MatchesVowelOnlyTerms()
    {
        using var index = SearchIndex.OfValues("word", "aaa", "bee", "ooo", "cat", "dog");

        index.AssertFinds(new RegexpQuery("word", "^[aeiou]+$"), 0, 2);
    }

    [Fact(DisplayName = "Regexp Query: Anchored Full Match Only Exact Term Matches")]
    public void RegexpQuery_AnchoredFullMatch_OnlyExactTermMatches()
    {
        using var index = SearchIndex.OfValues("word", "exactly", "exact", "inexact");

        index.AssertFinds(new RegexpQuery("word", "^exact$"), 1);
    }

    [Fact(DisplayName = "Regexp Query: Dot Wildcard Matches Single Char")]
    public void RegexpQuery_DotWildcard_MatchesSingleChar()
    {
        using var index = SearchIndex.OfValues("word", "cat", "coat", "cut", "cot", "ct");

        index.AssertFinds(new RegexpQuery("word", "^c.t$"), 0, 2, 3);
    }

    #endregion

    #region FunctionScoreQuery — missing numeric field

    [Fact(DisplayName = "Function Score Query: Missing Numeric Field Doc Still Returned")]
    public void FunctionScoreQuery_MissingNumericField_DocStillReturned()
    {
        var dir = new MMapDirectory(SubDir("fsq_missing"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        // Doc 0: has the boost field
        var doc0 = new LeanDocument();
        doc0.Add(new TextField("body", "hello world"));
        doc0.Add(new NumericField("boost", 10.0));
        writer.AddDocument(doc0);

        // Doc 1: matches inner query but has NO boost field
        var doc1 = new LeanDocument();
        doc1.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc1);

        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var fsq = new FunctionScoreQuery(
            new TermQuery("body", "hello"), "boost", ScoreMode.Multiply);
        var results = searcher.Search(fsq, 10, TestContext.Current.CancellationToken);

        _output.WriteLine($"FunctionScoreQuery with missing field → {results.TotalHits} hits");
        foreach (var sd in results.ScoreDocs)
            _output.WriteLine($"  DocId={sd.DocId} Score={sd.Score:F4}");

        // Both docs should be returned (doc without boost should get a default score)
        Assert.Equal(2, results.TotalHits);
    }

    #endregion

    #region TopDocs — topN > totalHits

    [Fact(DisplayName = "Search: Top N Greater Than Total Hits Returns Total Hits Only")]
    public void Search_TopNGreaterThanTotalHits_ReturnsTotalHitsOnly()
    {
        var dir = new MMapDirectory(SubDir("topn_exceeds"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        for (int i = 0; i < 3; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "match"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "match"), 100, TestContext.Current.CancellationToken);

        _output.WriteLine($"TopN=100, actual matches=3 → ScoreDocs.Length={results.ScoreDocs.Length}");
        Assert.Equal(3, results.TotalHits);
        Assert.Equal(3, results.ScoreDocs.Length);
    }

    #endregion
}
