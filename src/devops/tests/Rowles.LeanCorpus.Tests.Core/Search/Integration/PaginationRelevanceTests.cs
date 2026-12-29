using Rowles.LeanCorpus.Tests.Core.Fixtures;
using System.Text;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class PaginationRelevanceTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public PaginationRelevanceTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact]
    public void SearchAfter_ScoreCursorUsesDocIdAsTieBreaker()
    {
        using var searcher = CreateSearcher(
            nameof(SearchAfter_ScoreCursorUsesDocIdAsTieBreaker),
            ("a", "common", 1),
            ("b", "common", 1),
            ("c", "common", 1),
            ("d", "common", 1));
        var query = new TermQuery("body", "common");

        var first = searcher.Search(query, 2, TestContext.Current.CancellationToken);
        var second = searcher.SearchAfter(first.ScoreDocs[^1], query, 2);

        Assert.Equal(new[] { 0, 1 }, first.ScoreDocs.Select(static hit => hit.DocId));
        Assert.Equal(new[] { 2, 3 }, second.ScoreDocs.Select(static hit => hit.DocId));
        Assert.Equal(4, second.TotalHits);
    }

    [Fact]
    public void SearchAfter_MultipleSortFieldsPreserveCursorOrder()
    {
        using var searcher = CreateSearcher(
            nameof(SearchAfter_MultipleSortFieldsPreserveCursorOrder),
            ("a", "common", 3),
            ("b", "common", 2),
            ("c", "other common", 1),
            ("d", "other common", 4));
        var query = new TermQuery("body", "common");
        var sorts = new[]
        {
            SortField.String("group"),
            SortField.Numeric("rank", descending: true)
        };

        var first = searcher.Search(query, 2, sorts);
        var second = searcher.SearchAfter(first.ScoreDocs[^1], query, 2, sorts);
        var ids = second.ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0])
            .ToArray();

        Assert.Equal(new[] { "d", "c" }, ids);
    }

    [Fact]
    public void QueryRescorer_DoesNotIntroduceSecondPassOnlyDocuments()
    {
        using var searcher = CreateSearcher(
            nameof(QueryRescorer_DoesNotIntroduceSecondPassOnlyDocuments),
            ("candidate", "common", 1),
            ("outside", "preferred", 2));
        var firstPass = searcher.Search(new TermQuery("body", "common"), 1, TestContext.Current.CancellationToken);

        var rescored = new QueryRescorer(
            new TermQuery("body", "preferred"),
            firstPassWeight: 2,
            secondPassWeight: 10)
            .Rescore(searcher, firstPass, 10);

        Assert.Single(rescored.ScoreDocs);
        Assert.Equal(firstPass.ScoreDocs[0].DocId, rescored.ScoreDocs[0].DocId);
        Assert.Equal(firstPass.ScoreDocs[0].Score * 2, rescored.ScoreDocs[0].Score, 5);
    }

    [Fact]
    public void DoubleValuesSource_ComposesNumericFieldsConstantsAndScores()
    {
        using var searcher = CreateSearcher(
            nameof(DoubleValuesSource_ComposesNumericFieldsConstantsAndScores),
            ("low", "common", 1),
            ("high", "common", 5));
        var source = DoubleValuesSource.FromDoubleField("rank")
            .Multiply(DoubleValuesSource.Constant(2))
            .Add(DoubleValuesSource.Scores);

        var results = searcher.Search(new FunctionQuery(source), 2, TestContext.Current.CancellationToken);

        Assert.Equal("high", searcher.GetStoredFields(results.ScoreDocs[0].DocId)["id"][0]);
        Assert.Equal([11f, 3f], results.ScoreDocs.Select(static hit => hit.Score));
    }

    [Fact]
    public void FunctionScoreQuery_AcceptsComposedValuesSource()
    {
        using var searcher = CreateSearcher(
            nameof(FunctionScoreQuery_AcceptsComposedValuesSource),
            ("low", "common", 1),
            ("high", "common", 5));
        var source = DoubleValuesSource.FromDoubleField("rank")
            .Add(DoubleValuesSource.Constant(1));
        var query = new FunctionScoreQuery(
            new TermQuery("body", "common"),
            source,
            ScoreMode.Multiply);

        var results = searcher.Search(query, 2, TestContext.Current.CancellationToken);

        Assert.Equal("high", searcher.GetStoredFields(results.ScoreDocs[0].DocId)["id"][0]);
        float plain = searcher.Search(new TermQuery("body", "common"), 1, TestContext.Current.CancellationToken).ScoreDocs[0].Score;
        Assert.Equal([6 * plain, 2 * plain], results.ScoreDocs.Select(static hit => hit.Score));
    }

    [Fact]
    public void ExtendedSpanQueriesComposePositionAwareMatches()
    {
        using var index = SearchIndex.OfTexts("alpha beta gamma", "beta alpha", "alphabet gamma", "alpha gamma beta", "beta alpha gamma");
        var alpha = new SpanTermQuery("body", "alpha");
        var beta = new SpanTermQuery("body", "beta");
        var gamma = new SpanTermQuery("body", "gamma");
        var enclosing = new SpanNearQuery([alpha, gamma], slop: 1, inOrder: true);

        index.AssertFinds(new SpanFirstQuery(beta, end: 1), 1, 4);
        // The last two have the words, but "beta" stands outside.
        index.AssertFinds(enclosing, 0, 3, 4);
        index.AssertFinds(new SpanContainingQuery(enclosing, beta), 0);
        index.AssertFinds(new SpanWithinQuery(beta, enclosing), 0);
        index.AssertFinds(new SpanMultiTermQueryWrapper(new PrefixQuery("body", "alph")), 0, 1, 2, 3, 4);
        index.AssertFinds(new SpanMultiTermQueryWrapper(new PrefixQuery("body", "alphab")), 2);
    }

    [Fact]
    public void FieldMaskingSpanQuery_AllowsCrossFieldPositionComposition()
    {
        using var index = SearchIndex.Of(
            SearchIndex.Document(new TextField("title", "lead alpha"), new TextField("body", "beta")),
            SearchIndex.Document(new TextField("title", "alpha lead"), new TextField("body", "beta")),
            SearchIndex.Document(new TextField("title", "one two alpha"), new TextField("body", "beta")));
        var query = new SpanNearQuery(
            [
                new SpanTermQuery("body", "beta"),
                new FieldMaskingSpanQuery(new SpanTermQuery("title", "alpha"), "body")
            ],
            slop: 0,
            inOrder: true);

        // Only there does "alpha" stand straight after the position of "beta".
        index.AssertFinds(query, 0);
    }

    [Fact]
    public void AnalysingQueryParser_AnalysesWildcardLiteralSections()
    {
        var parser = new AnalysingQueryParser("body", new StandardAnalyser());

        Assert.Equal("quick", Assert.IsType<PrefixQuery>(parser.Parse("QUICK*")).Prefix);
        Assert.Equal("qu*ck?ly*end", Assert.IsType<WildcardQuery>(parser.Parse("QU*CK?LY*END")).Pattern);
    }

    [Fact]
    public void AnalysingQueryParser_AnalysesRangeBounds()
    {
        var parser = new AnalysingQueryParser("body", new StandardAnalyser());

        var query = Assert.IsType<TermRangeQuery>(parser.Parse("[ALPHA TO OMEGA]"));

        Assert.Equal("alpha", query.LowerTerm);
        Assert.Equal("omega", query.UpperTerm);
    }

    [Fact]
    public void ComplexPhraseQueryParser_RejectsEmbeddedSyntaxWithoutPositionPreservingGrammar()
    {
        var parser = new ComplexPhraseQueryParser("body", new StandardAnalyser());

        var exception = Assert.Throws<QueryParseException>(
            () => parser.Parse("\"(quick OR fast) bro*\"~1"));

        Assert.Contains("position-preserving grammar", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComplexPhraseQueryParser_RejectsConstantScoreClauseInsteadOfDroppingItsScore()
    {
        var parser = new ComplexPhraseQueryParser("body", new StandardAnalyser());
        const string queryText = "\"foo^=2 bar\"";

        var exception = Assert.Throws<QueryParseException>(
            () => parser.Parse(queryText));

        Assert.Equal(
            "Complex phrase syntax supports flat alternatives only; other embedded operators remain unsupported until a position-preserving grammar is available.",
            exception.Message);
        Assert.Equal(queryText.IndexOf('^'), exception.Offset);
    }

    [Fact]
    public void ComplexPhraseQueryParser_PunctuationPreservesAllAnalyserTokensAndPositions()
    {
        var parser = new ComplexPhraseQueryParser("body", new StandardAnalyser());

        var slashPhrase = Assert.IsType<PhraseQuery>(parser.Parse("\"foo/bar baz\""));
        Assert.Equal(["foo", "bar", "baz"], slashPhrase.Terms);
        Assert.Equal([0, 1, 2], slashPhrase.Positions);

        foreach (string mark in new[] { "-", ",", ";", "&", "!", "\\?", "\\(", "\\[", "\\~", "\\|" })
        {
            var phrase = Assert.IsType<PhraseQuery>(parser.Parse($"\"foo{mark}bar baz\""));
            Assert.Equal(["foo", "bar", "baz"], phrase.Terms);
            Assert.Equal([0, 1, 2], phrase.Positions);
        }

        var escapedWildcardPhrase = Assert.IsType<PhraseQuery>(parser.Parse("\"foo\\*bar baz\""));
        Assert.Equal(["foo", "bar", "baz"], escapedWildcardPhrase.Terms);
        Assert.Equal([0, 1, 2], escapedWildcardPhrase.Positions);
    }

    [Fact]
    public void TermsQuery_MatchesUtf8Terms()
    {
        using var index = SearchIndex.OfTexts("café", "東京", "unused");
        var query = new TermsQuery(
            "body",
            Encoding.UTF8.GetBytes("東京"),
            Encoding.UTF8.GetBytes("café"),
            Encoding.UTF8.GetBytes("東京"));

        Assert.Equal(["café", "東京"], query.Terms.Select(static term => Encoding.UTF8.GetString(term.Span)));
        Assert.Equal(2, index.Searcher.Count(query));
        index.AssertFinds(query, 0, 1);
    }

    private IndexSearcher CreateSearcher(
        string name,
        params (string Id, string Body, double Rank)[] documents)
    {
        string path = SubDir(name);
        var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            foreach (var document in documents)
            {
                var value = new LeanDocument();
                value.Add(new StringField("id", document.Id));
                value.Add(new TextField("body", document.Body));
                value.Add(new StringField(
                    "group",
                    document.Body.StartsWith("other", StringComparison.Ordinal) ? "two" : "one"));
                value.Add(new NumericField("rank", document.Rank));
                writer.AddDocument(value);
            }
            writer.Commit();
        }

        return new IndexSearcher(directory);
    }

    private static string[] GetIds(IndexSearcher searcher, Query query)
        => searcher.Search(query, 10).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0])
            .OrderBy(static id => id)
            .ToArray();

    private string SubDir(string name)
    {
        string path = Path.Combine(_fixture.Path, name);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        return path;
    }
}
