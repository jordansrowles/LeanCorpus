using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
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
/// Tests for Stage 1 new query types: TermRangeQuery, ConstantScoreQuery, DisjunctionMaxQuery, RegexpQuery.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class NewQueryTypesTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public NewQueryTypesTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string SubDir(string name)
    {
        var path = System.IO.Path.Combine(_fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    #region TermRangeQuery

    [Fact(DisplayName = "Term Range Query: Inclusive Both Bounds Returns Matching Terms")]
    public void TermRangeQuery_InclusiveBothBounds_ReturnsMatchingTerms()
    {
        using var index = SearchIndex.OfValues("fruit", "elderberry", "apple", "banana", "cherry", "date");

        index.AssertFinds(new TermRangeQuery("fruit", "banana", "date"), 2, 3, 4);
    }

    [Fact(DisplayName = "Term Range Query: Exclusive Bounds Excludes Boundary Terms")]
    public void TermRangeQuery_ExclusiveBounds_ExcludesBoundaryTerms()
    {
        using var index = SearchIndex.OfValues("fruit", "elderberry", "apple", "banana", "cherry", "date");

        index.AssertFinds(new TermRangeQuery("fruit", "banana", "date", includeLower: false, includeUpper: false), 3);
        index.AssertFinds(new TermRangeQuery("fruit", "banana", "date", includeLower: false), 3, 4);
        index.AssertFinds(new TermRangeQuery("fruit", "banana", "date", includeUpper: false), 2, 3);
    }

    [Fact(DisplayName = "Term Range Query: Null Lower Start From Beginning")]
    public void TermRangeQuery_NullLower_StartFromBeginning()
    {
        using var index = SearchIndex.OfValues("fruit", "elderberry", "apple", "banana", "cherry", "date");

        index.AssertFinds(new TermRangeQuery("fruit", null, "banana"), 1, 2);
    }

    [Fact(DisplayName = "Term Range Query: Null Upper Goes To End")]
    public void TermRangeQuery_NullUpper_GoesToEnd()
    {
        using var index = SearchIndex.OfValues("fruit", "elderberry", "apple", "banana", "cherry", "date");

        index.AssertFinds(new TermRangeQuery("fruit", "date", null), 0, 4);
    }

    #endregion

    #region ConstantScoreQuery

    [Fact(DisplayName = "Constant Score Query: All Matches Have Same Score")]
    public void ConstantScoreQuery_AllMatchesHaveSameScore()
    {
        using var index = SearchIndex.OfTexts("hello world", "goodbye", "hello hello hello", "hello");

        var results = index.Search(new ConstantScoreQuery(new TermQuery("body", "hello"), 5.0f));

        results.AssertDocuments(0, 2, 3);
        Assert.All(results.ScoreDocs, static hit => Assert.Equal(5.0f, hit.Score));
    }

    [Fact(DisplayName = "Constant Score Query: Empty Inner Query Returns Empty")]
    public void ConstantScoreQuery_EmptyInnerQuery_ReturnsEmpty()
    {
        var dir = new MMapDirectory(SubDir("csq_empty"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new ConstantScoreQuery(new TermQuery("body", "notfound")), 10, TestContext.Current.CancellationToken);
        Assert.Equal(0, results.TotalHits);
    }

    [Fact(DisplayName = "Constant Score Query: Does Not Drop Matches Above Ten Thousand")]
    public void ConstantScoreQuery_DoesNotDropMatchesAboveTenThousand()
    {
        var dir = new MMapDirectory(SubDir("csq_over_10000"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 20_000 });
        for (int i = 0; i < 10_025; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("tag", "needleword"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new ConstantScoreQuery(new TermQuery("tag", "needleword")), 1, TestContext.Current.CancellationToken);

        Assert.Equal(10_025, results.TotalHits);
    }

    #endregion

    #region DisjunctionMaxQuery

    [Fact(DisplayName = "Disjunction Max Query: Score Is Max Of Matching Clauses")]
    public void DisjunctionMaxQuery_ScoreIsMaxOfMatchingClauses()
    {
        using var index = SearchIndex.Of(
            SearchIndex.Document(new TextField("title", "corpus search engine")),
            SearchIndex.Document(new TextField("title", "corpus"), new TextField("body", "corpus")),
            SearchIndex.Document(new TextField("title", "other"), new TextField("body", "other words")));
        var title = new TermQuery("title", "corpus");
        var body = new TermQuery("body", "corpus");
        var either = new DisjunctionMaxQuery().Add(title).Add(body);

        index.AssertFinds(either, 0, 1);
        Assert.Equal(index.Score(title, 0), index.Score(either, 0));
        Assert.Equal(Math.Max(index.Score(title, 1), index.Score(body, 1)), index.Score(either, 1));
    }

    [Fact(DisplayName = "Disjunction Max Query: Tie Breaker Applied")]
    public void DisjunctionMaxQuery_TieBreakerApplied()
    {
        using var index = SearchIndex.Of(SearchIndex.Document(new TextField("title", "corpus"), new TextField("body", "corpus corpus words")));
        var title = new TermQuery("title", "corpus");
        var body = new TermQuery("body", "corpus");
        float best = Math.Max(index.Score(title, 0), index.Score(body, 0));
        float other = Math.Min(index.Score(title, 0), index.Score(body, 0));

        Assert.Equal(best, index.Score(new DisjunctionMaxQuery(0.0f).Add(title).Add(body), 0));
        Assert.Equal(best + (0.5f * other), index.Score(new DisjunctionMaxQuery(0.5f).Add(title).Add(body), 0), 1e-5f);
    }

    [Fact(DisplayName = "Disjunction Max Query: Does Not Drop Matches Above Ten Thousand")]
    public void DisjunctionMaxQuery_DoesNotDropMatchesAboveTenThousand()
    {
        var dir = new MMapDirectory(SubDir("dmq_over_10000"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 20_000 });
        for (int i = 0; i < 10_025; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("tag", "needleword"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var dmq = new DisjunctionMaxQuery();
        dmq.Add(new TermQuery("tag", "needleword"));
        var results = searcher.Search(dmq, 1, TestContext.Current.CancellationToken);

        Assert.Equal(10_025, results.TotalHits);
    }

    #endregion

    #region RegexpQuery

    [Fact(DisplayName = "Regexp Query: Matches Terms By Pattern")]
    public void RegexpQuery_MatchesTermsByPattern()
    {
        using var index = SearchIndex.OfValues("word", "cat", "car", "card", "dog", "cargo");

        // The pattern has to fit the whole term (ADR048).
        index.AssertFinds(new RegexpQuery("word", "^car"), 1);
        index.AssertFinds(new RegexpQuery("word", "car.*"), 1, 2, 4);
    }

    [Fact(DisplayName = "Regexp Query: No Match Returns Empty")]
    public void RegexpQuery_NoMatch_ReturnsEmpty()
    {
        var dir = new MMapDirectory(SubDir("rxq_nomatch"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new StringField("word", "hello"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new RegexpQuery("word", "^xyz"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(0, results.TotalHits);
    }

    #endregion

    #region CancellationToken

    [Fact(DisplayName = "Search: With Cancellation Token Uncancelled Returns Results")]
    public void Search_WithCancellationToken_Uncancelled_ReturnsResults()
    {
        var dir = new MMapDirectory(SubDir("ct_normal"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var cts = new CancellationTokenSource();
        var results = searcher.Search(new TermQuery("body", "hello"), 10, cts.Token);
        Assert.Equal(1, results.TotalHits);
    }

    [Fact(DisplayName = "Search: With Cancellation Token Already Cancelled Throws")]
    public void Search_WithCancellationToken_AlreadyCancelled_Throws()
    {
        var dir = new MMapDirectory(SubDir("ct_cancelled"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
        {
            var bq = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "hello"), Occur.Must)
                .Build();
            searcher.Search(bq, 10, cts.Token);
        });
    }

    #endregion

    #region Suggest

    [Fact(DisplayName = "Suggest: Returns Top N Matching Prefixes")]
    public void Suggest_ReturnsTopNMatchingPrefixes()
    {
        using var index = SearchIndex.OfValues("word",
            "searcher", "other", "searching", "search", "other", "search", "searching", "search", "other", "other");

        Assert.Equal(
            [("search", 3), ("searching", 2), ("searcher", 1)],
            index.Searcher.Suggest("search", "word", 10).Select(static suggestion => (suggestion.Term, suggestion.DocFreq)));
        Assert.Equal(["search", "searching"], index.Searcher.Suggest("search", "word", 2).Select(static suggestion => suggestion.Term));
    }

    [Fact(DisplayName = "Suggest: No Prefix Returns Empty")]
    public void Suggest_NoPrefix_ReturnsEmpty()
    {
        var dir = new MMapDirectory(SubDir("suggest_noprefix"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new StringField("word", "hello"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var suggestions = searcher.Suggest("xyz", "word", 5);
        Assert.Empty(suggestions);
    }

    [Fact(DisplayName = "Suggest: Top N Limit Honoured")]
    public void Suggest_TopNLimit_Honoured()
    {
        var dir = new MMapDirectory(SubDir("suggest_topn"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        foreach (var w in new[] { "apple", "application", "apply", "apt" })
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("word", w));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var suggestions = searcher.Suggest("ap", "word", 2);
        Assert.Equal(2, suggestions.Count);
    }

    #endregion
}
