using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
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
/// Contains unit tests for Advanced Search.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class AdvancedSearchTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public AdvancedSearchTests(TestDirectoryFixture fixture, ITestOutputHelper output)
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

    #region Prefix Query

    [Fact(DisplayName = "Prefix Query: Matches Terms With Prefix")]
    public void PrefixQuery_MatchesTermsWithPrefix()
    {
        using var index = SearchIndex.OfTexts("search", "other", "searching", "sear", "searched");

        index.AssertFinds(new PrefixQuery("body", "search"), 0, 2, 4);
    }

    /// <param name="queryType">The queryType value for the test case.</param>
    /// <param name="pattern">The pattern value for the test case.</param>
    [Theory(DisplayName = "Pattern Query: Multiple Matching Terms In Document Returns Document Once")]
    [InlineData("prefix", "word")]
    [InlineData("wildcard", "word*")]
    [InlineData("wildcard", "*ord*")]
    public void PatternQuery_MultipleMatchingTermsInDocument_ReturnsDocumentOnce(string queryType, string pattern)
    {
        // The second and third document need the later words to be looked up as well.
        using var index = SearchIndex.OfTexts("word wordy wordless", "wordless", "wordy", "other");

        index.AssertFinds(queryType == "prefix" ? new PrefixQuery("body", pattern) : new WildcardQuery("body", pattern), 0, 1, 2);
    }

    [Fact(DisplayName = "Prefix Query: No Match Returns Empty")]
    public void PrefixQuery_NoMatch_ReturnsEmpty()
    {
        var dir = new MMapDirectory(SubDir("prefix_nomatch"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new PrefixQuery("body", "xyz"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(0, results.TotalHits);
    }

    #endregion

    #region Wildcard Query

    [Fact(DisplayName = "Wildcard Query: Question Mark Matches Single Char")]
    public void WildcardQuery_QuestionMark_MatchesSingleChar()
    {
        using var index = SearchIndex.OfTexts("test", "text", "tent", "tilt", "tet", "teapot");

        index.AssertFinds(new WildcardQuery("body", "te?t"), 0, 1, 2);
    }

    [Fact(DisplayName = "Wildcard Query: Asterisk Matches Multiple Chars")]
    public void WildcardQuery_Asterisk_MatchesMultipleChars()
    {
        var dir = new MMapDirectory(SubDir("wildcard_multi"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        foreach (var t in new[] { "running", "runner", "run", "other" })
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", t));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new WildcardQuery("body", "run*"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(3, results.TotalHits);
    }

    #endregion

    #region Fuzzy Query

    [Fact(DisplayName = "Fuzzy Query: One Edit Distance Matches Typo")]
    public void FuzzyQuery_OneEditDistance_MatchesTypo()
    {
        var dir = new MMapDirectory(SubDir("fuzzy_1edit"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        foreach (var t in new[] { "lucene", "lusene", "lycexe", "other" })
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", t));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new FuzzyQuery("body", "lucene", 1), 10, TestContext.Current.CancellationToken);
        var bodies = results.ScoreDocs
            .Select(scoreDoc => searcher.GetStoredFields(scoreDoc.DocId)["body"][0])
            .ToArray();

        Assert.Equal(2, results.TotalHits);
        Assert.Contains("lucene", bodies);
        Assert.Contains("lusene", bodies);
        Assert.DoesNotContain("lycexe", bodies);
    }

    [Fact(DisplayName = "Fuzzy Query: Exact Match Includes Zero Distance")]
    public void FuzzyQuery_ExactMatch_IncludesZeroDistance()
    {
        var dir = new MMapDirectory(SubDir("fuzzy_exact"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "precision"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new FuzzyQuery("body", "precision", 2), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
    }

    [Fact(DisplayName = "Fuzzy Query: Beyond Threshold No Match")]
    public void FuzzyQuery_BeyondThreshold_NoMatch()
    {
        using var index = SearchIndex.OfTexts("abcdef", "uvwxyz");
        var twoAway = "abxyef";

        index.AssertFinds(new FuzzyQuery("body", twoAway, 1));
        index.AssertFinds(new FuzzyQuery("body", twoAway, 2), 0);
    }

    [Fact(DisplayName = "Fuzzy Query: Benchmark Terms Match Expected Documents")]
    public void FuzzyQuery_BenchmarkTerms_MatchExpectedDocuments()
    {
        var dir = new MMapDirectory(SubDir("fuzzy_benchmark_terms"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        AddBody(writer, "government policy");
        AddBody(writer, "president statement");
        AddBody(writer, "markets rally");
        AddBody(writer, "governor market pressure");
        AddBody(writer, "unrelated archive");
        writer.Commit();

        using var searcher = new IndexSearcher(dir);

        AssertMatchedBodies(searcher, new FuzzyQuery("body", "goverment", 1), "government policy");
        AssertMatchedBodies(searcher, new FuzzyQuery("body", "presiden", 1), "president statement");
        AssertMatchedBodies(searcher, new FuzzyQuery("body", "markts", 1), "markets rally");
    }

    [Fact(DisplayName = "Fuzzy Query: Multiple Term Expansions Count A Document Once")]
    public void FuzzyQuery_MultipleTermExpansions_CountDocumentOnce()
    {
        using var index = SearchIndex.OfTexts("goverment government", "government", "other", "goverment");

        index.AssertFinds(new FuzzyQuery("body", "goverment", 1), 0, 1, 3);
    }

    [Fact(DisplayName = "Fuzzy Query: Max Expansions Keeps Closest Terms")]
    public void FuzzyQuery_MaxExpansions_KeepsClosestTerms()
    {
        var dir = new MMapDirectory(SubDir("fuzzy_max_expansions"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        AddBody(writer, "markts");
        AddBody(writer, "markets");
        AddBody(writer, "market");
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new FuzzyQuery("body", "markts", maxEdits: 2, maxExpansions: 1), 10, TestContext.Current.CancellationToken);

        Assert.Equal(1, results.TotalHits);
        Assert.Equal("markts", searcher.GetStoredFields(results.ScoreDocs[0].DocId)["body"][0]);
    }

    #endregion

    #region Levenshtein Distance

    [Fact(DisplayName = "Levenshtein Distance: Identical Strings Returns Zero")]
    public void LevenshteinDistance_IdenticalStrings_ReturnsZero()
    {
        Assert.Equal(0, LevenshteinDistance.Compute("hello", "hello"));
    }

    [Fact(DisplayName = "Levenshtein Distance: One Insertion Returns One")]
    public void LevenshteinDistance_OneInsertion_ReturnsOne()
    {
        Assert.Equal(1, LevenshteinDistance.Compute("cat", "cats"));
    }

    [Fact(DisplayName = "Levenshtein Distance: One Substitution Returns One")]
    public void LevenshteinDistance_OneSubstitution_ReturnsOne()
    {
        Assert.Equal(1, LevenshteinDistance.Compute("cat", "bat"));
    }

    [Fact(DisplayName = "Levenshtein Distance: Empty Strings Returns Other Length")]
    public void LevenshteinDistance_EmptyStrings_ReturnsOtherLength()
    {
        Assert.Equal(5, LevenshteinDistance.Compute("", "hello"));
        Assert.Equal(3, LevenshteinDistance.Compute("abc", ""));
        Assert.Equal(0, LevenshteinDistance.Compute("", ""));
    }

    #endregion

    #region Proximity / Slop

    [Fact(DisplayName = "Phrase Query: With Slop Matches Non Adjacent Terms")]
    public void PhraseQuery_WithSlop_MatchesNonAdjacentTerms()
    {
        using var index = SearchIndex.OfTexts("quick brown fox jumps", "quick one two fox", "fox brown quick", "quick fox");

        index.AssertFinds(new PhraseQuery("body", 1, "quick", "fox"), 0, 3);
    }

    [Fact(DisplayName = "Phrase Query: Slop Too Small No Match")]
    public void PhraseQuery_SlopTooSmall_NoMatch()
    {
        using var index = SearchIndex.OfTexts("quick brown fox jumps");

        index.AssertFinds(new PhraseQuery("body", 1, "quick", "jumps"));
        index.AssertFinds(new PhraseQuery("body", 2, "quick", "jumps"), 0);
    }

    [Fact(DisplayName = "Phrase Query: Exact Phrase Slop 0 Matches Adjacent Only")]
    public void PhraseQuery_ExactPhraseSlop0_MatchesAdjacentOnly()
    {
        var dir = new MMapDirectory(SubDir("slop_zero"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc1 = new LeanDocument();
        doc1.Add(new TextField("body", "quick brown"));
        writer.AddDocument(doc1);

        var doc2 = new LeanDocument();
        doc2.Add(new TextField("body", "quick red brown"));
        writer.AddDocument(doc2);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var pq = new PhraseQuery("body", "quick", "brown");
        var results = searcher.Search(pq, 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
        Assert.Equal(0, results.ScoreDocs[0].DocId);
    }

    [Fact(DisplayName = "Phrase Query: Explicit Positions Match An Exact Gap")]
    public void PhraseQuery_ExplicitPositions_MatchExactGap()
    {
        var dir = new MMapDirectory(SubDir("phrase_explicit_positions"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        AddBody(writer, "quick brown");
        AddBody(writer, "quick red brown");
        AddBody(writer, "quick red green brown");
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var query = new PhraseQuery("body", ["quick", "brown"], [0, 2]);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.Single(results.ScoreDocs);
        Assert.Equal(
            "quick red brown",
            searcher.GetStoredFields(results.ScoreDocs[0].DocId)["body"][0]);
    }

    [Fact(DisplayName = "Phrase Query: Exact Three Word Matches Adjacent Terms")]
    public void PhraseQuery_ExactThreeWord_MatchesAdjacentTerms()
    {
        var dir = new MMapDirectory(SubDir("phrase_exact_three"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        AddBody(writer, "new york city guide");
        AddBody(writer, "new fast york city");
        AddBody(writer, "new york old city");
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new PhraseQuery("body", "new", "york", "city"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(1, results.TotalHits);
        Assert.Equal("new york city guide", searcher.GetStoredFields(results.ScoreDocs[0].DocId)["body"][0]);
    }

    [Fact(DisplayName = "Phrase Query: Slop One Allows One Gap On Adjacent Links")]
    public void PhraseQuery_SlopOne_AllowsOneGapOnAdjacentLinks()
    {
        var dir = new MMapDirectory(SubDir("phrase_slop_one"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        AddBody(writer, "the quick agile brown fox");
        AddBody(writer, "the quick agile bright brown fox");
        AddBody(writer, "the brown quick fox");
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new PhraseQuery("body", 1, "quick", "brown", "fox"), 10, TestContext.Current.CancellationToken);
        var bodies = results.ScoreDocs
            .Select(scoreDoc => searcher.GetStoredFields(scoreDoc.DocId)["body"][0])
            .ToArray();

        Assert.Equal(1, results.TotalHits);
        Assert.Contains("the quick agile brown fox", bodies);
    }

    [Fact(DisplayName = "Phrase Query: Repeated Term Uses Ordered Positions")]
    public void PhraseQuery_RepeatedTerm_UsesOrderedPositions()
    {
        var dir = new MMapDirectory(SubDir("phrase_repeated_term"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        AddBody(writer, "alpha alpha beta");
        AddBody(writer, "alpha beta alpha");
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new PhraseQuery("body", "alpha", "alpha"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(1, results.TotalHits);
        Assert.Equal("alpha alpha beta", searcher.GetStoredFields(results.ScoreDocs[0].DocId)["body"][0]);
    }

    #endregion

    #region Field-Level Boosting

    [Fact(DisplayName = "Boosting: Higher Boost Produces Higher Score")]
    public void Boosting_HigherBoost_ProducesHigherScore()
    {
        var dir = new MMapDirectory(SubDir("boost_score"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        // Need multiple docs so BM25 IDF gives non-zero scores
        var doc1 = new LeanDocument();
        doc1.Add(new TextField("body", "important data"));
        writer.AddDocument(doc1);

        var doc2 = new LeanDocument();
        doc2.Add(new TextField("body", "other data only"));
        writer.AddDocument(doc2);

        writer.Commit();

        using var searcher = new IndexSearcher(dir);

        var unboosted = new TermQuery("body", "important");
        var boosted = new TermQuery("body", "important") { Boost = 3.0f };

        var r1 = searcher.Search(unboosted, 10, TestContext.Current.CancellationToken);
        var r2 = searcher.Search(boosted, 10, TestContext.Current.CancellationToken);

        Assert.Equal(1, r1.TotalHits);
        Assert.Equal(1, r2.TotalHits);
        Assert.True(r2.ScoreDocs[0].Score > r1.ScoreDocs[0].Score,
            $"Boosted score {r2.ScoreDocs[0].Score} should be > unboosted {r1.ScoreDocs[0].Score}");
    }

    #endregion

    #region Update Documents

    [Fact(DisplayName = "Update Document: Replaces Existing")]
    public void UpdateDocument_ReplacesExisting()
    {
        var dirPath = SubDir("update_doc");
        var dir = new MMapDirectory(dirPath);
        var config = new IndexWriterConfig { MaxBufferedDocs = 1000 };
        using var writer = new IndexWriter(dir, config);

        var doc1 = new LeanDocument();
        doc1.Add(new TextField("id", "doc1"));
        doc1.Add(new TextField("body", "alpha content here"));
        writer.AddDocument(doc1);

        var doc2 = new LeanDocument();
        doc2.Add(new TextField("id", "doc2"));
        doc2.Add(new TextField("body", "gamma content here"));
        writer.AddDocument(doc2);

        writer.Commit();

        var replacement = new LeanDocument();
        replacement.Add(new TextField("id", "doc1"));
        replacement.Add(new TextField("body", "beta content here"));
        writer.UpdateDocument("id", "doc1", replacement);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var alphaResults = searcher.Search(new TermQuery("body", "alpha"), 10, TestContext.Current.CancellationToken);
        var betaResults = searcher.Search(new TermQuery("body", "beta"), 10, TestContext.Current.CancellationToken);
        var gammaResults = searcher.Search(new TermQuery("body", "gamma"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(0, alphaResults.TotalHits);
        Assert.Equal(1, betaResults.TotalHits);
        Assert.Equal(1, gammaResults.TotalHits);
    }

    #endregion

    #region Per-Field Analysers

    [Fact(DisplayName = "Per Field Analyser: Different Fields Use Different Analysis")]
    public void PerFieldAnalyser_DifferentFieldsUseDifferentAnalysis()
    {
        var dir = new MMapDirectory(SubDir("perfield_analyser"));
        var config = new IndexWriterConfig
        {
            FieldAnalysers =
            {
                ["exact"] = new Analyser(new Tokeniser()) // no lowercase, no stop words
            }
        };
        using var writer = new IndexWriter(dir, config);

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "The Quick Brown Fox"));
        doc.Add(new TextField("exact", "The Quick Brown Fox"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);

        // "the" should be stop-word removed from "body" (default analyser)
        var bodyThe = searcher.Search(new TermQuery("body", "the"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(0, bodyThe.TotalHits);

        // "The" should be in "exact" field (no lowercase, no stop word removal)
        var exactThe = searcher.Search(new TermQuery("exact", "The"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, exactThe.TotalHits);
    }

    #endregion

    #region Concurrent Indexing

    [Fact(DisplayName = "Concurrent Indexing: Parallel Adds All Docs Searchable")]
    public void ConcurrentIndexing_ParallelAdds_AllDocsSearchable()
    {
        var dir = new MMapDirectory(SubDir("concurrent_add"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        const int docsPerThread = 25;
        const int threadCount = 4;

        Parallel.For(0, threadCount, t =>
        {
            for (int i = 0; i < docsPerThread; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"thread{t}doc{i} common"));
                writer.AddDocument(doc);
            }
        });
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "common"), 200, TestContext.Current.CancellationToken);
        Assert.Equal(docsPerThread * threadCount, results.TotalHits);
        for (int t = 0; t < threadCount; t++)
        {
            for (int i = 0; i < docsPerThread; i++)
                Assert.Equal(1, searcher.Search(new TermQuery("body", $"thread{t}doc{i}"), 10, TestContext.Current.CancellationToken).TotalHits);
        }
    }

    #endregion

    #region Query-Time Analysis

    [Fact(DisplayName = "Query Time Analysis: String Search Matches Case Insensitive")]
    public void QueryTimeAnalysis_StringSearch_MatchesCaseInsensitive()
    {
        var dir = new MMapDirectory(SubDir("queryanalysis"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "The Quick Brown Fox"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(
            "Quick",
            "body",
            10,
            analyser: null,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
    }

    #endregion

    #region Stored Fields Compression

    [Fact(DisplayName = "Stored Fields Compression: Round-trip Preserves Data")]
    public void StoredFieldsCompression_RoundTrip_PreservesData()
    {
        // More documents than one block of stored fields holds.
        string[] bodies = [.. Enumerable.Range(0, 20).Select(static i => $"document number {i} with some content")];
        using var index = SearchIndex.OfTexts(bodies);

        index.AssertFinds(new TermQuery("body", "document"), [.. Enumerable.Range(0, 20)]);
        Assert.Equal(bodies, Enumerable.Range(0, 20).Select(document => Assert.Single(index.Searcher.GetStoredFields(document)["body"])));
    }

    #endregion

    #region Wildcard Pattern Matching Utility

    /// <param name="text">The text value for the test case.</param>
    /// <param name="pattern">The pattern value for the test case.</param>
    /// <param name="expected">The expected value for the test case.</param>
    [Theory(DisplayName = "Wildcard Query: Matches Correct Results")]
    [InlineData("test", "test", true)]
    [InlineData("test", "te?t", true)]
    [InlineData("test", "t*", true)]
    [InlineData("test", "*est", true)]
    [InlineData("test", "t*t", true)]
    [InlineData("test", "x*", false)]
    [InlineData("test", "te?", false)]
    [InlineData("café", "caf?", true)]
    [InlineData("café", "ca?", false)]
    [InlineData("", "*", true)]
    [InlineData("", "?", false)]
    public void WildcardQuery_Matches_CorrectResults(string text, string pattern, bool expected)
    {
        Assert.Equal(expected, WildcardQuery.Matches(text, pattern));
    }

    private static void AddBody(IndexWriter writer, string body)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("body", body));
        writer.AddDocument(doc);
    }

    private static void AssertMatchedBodies(IndexSearcher searcher, Query query, params string[] expectedBodies)
    {
        var results = searcher.Search(query, 10);
        var bodies = results.ScoreDocs
            .Select(scoreDoc => searcher.GetStoredFields(scoreDoc.DocId)["body"][0])
            .OrderBy(body => body, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expectedBodies.OrderBy(body => body, StringComparer.Ordinal), bodies);
    }

    #endregion
}
