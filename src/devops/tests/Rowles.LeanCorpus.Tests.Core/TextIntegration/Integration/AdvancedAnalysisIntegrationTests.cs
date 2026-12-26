using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core;
[Category(TestCategory.Integration)]
[Area(TestArea.TextIntegration)]
public sealed class AdvancedAnalysisIntegrationTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public AdvancedAnalysisIntegrationTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(DisplayName = "URL/email tokeniser: Indexes URLs And Email Addresses")]
    public void UrlEmailTokeniser_IndexesUrlsAndEmailAddresses()
    {
        using var directory = new MMapDirectory(SubDir("uax29_special_terms"));
        var analyser = new Analyser(new UrlEmailTokeniser(), new LowercaseFilter());

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "Reach dev@example.com or visit https://example.com/docs"));
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "dev@example.com"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "https://example.com/docs"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "MediaWiki Tokeniser With Type Filter: Indexes Category Terms Only")]
    public void MediaWikiTokeniser_WithTypeFilter_IndexesCategoryTermsOnly()
    {
        using var directory = new MMapDirectory(SubDir("mediawiki_category_only"));
        var analyser = new Analyser(
            new MediaWikiTokeniser(),
            new TypeTokenFilter([MediaWikiTokeniser.CategoryType]),
            new LowercaseFilter());

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "[[Category:Search Engines]] [[Main Page|Ignored Body]] == Heading == '''bold''' ''italic'' [https://example.com external] plain"));
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        foreach (string category in new[] { "search", "engines" })
            Assert.Equal(1, searcher.Search(new TermQuery("body", category), 10, TestContext.Current.CancellationToken).TotalHits);
        foreach (string other in new[] { "main", "page", "ignored", "body", "heading", "bold", "italic", "external", "plain", "category" })
            Assert.Equal(0, searcher.Search(new TermQuery("body", other), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Metaphone Filter: Phonetic Alternate Is Searchable")]
    public void MetaphoneFilter_PhoneticAlternate_IsSearchable()
    {
        using var directory = new MMapDirectory(SubDir("metaphone_index"));
        var analyser = new Analyser(new Tokeniser(), new LowercaseFilter(), new MetaphoneFilter(), new FlattenGraphFilter());

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            foreach (string body in new[] { "phone", "table" })
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", body));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        foreach (string term in new[] { "FN", "phone" })
        {
            var hits = searcher.Search(new TermQuery("body", term), 10, TestContext.Current.CancellationToken);
            Assert.Equal(0, Assert.Single(hits.ScoreDocs).DocId);
        }
    }

    [Fact(DisplayName = "Metaphone Filter: Same Position Alternate Preserves Phrase Matching")]
    public void MetaphoneFilter_SamePositionAlternate_PreservesPhraseMatching()
    {
        using var directory = new MMapDirectory(SubDir("metaphone_phrase"));
        var analyser = new Analyser(new Tokeniser(), new LowercaseFilter(), new MetaphoneFilter(), new FlattenGraphFilter());

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            foreach (string body in new[] { "phone book", "book phone" })
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", body));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        foreach (string first in new[] { "FN", "phone" })
        {
            var hits = searcher.Search(new PhraseQuery("body", first, "book"), 10, TestContext.Current.CancellationToken);
            Assert.Equal(0, Assert.Single(hits.ScoreDocs).DocId);
        }
    }

    [Fact(DisplayName = "CommonGrams Filter: Correct graph alternatives remain searchable after flattening")]
    public void CommonGramsFilter_GraphAlternatives_PreservePhraseAndBigramSearch()
    {
        using var directory = new MMapDirectory(SubDir("common_grams_graph"));
        var analyser = new Analyser(
            new Tokeniser(),
            new CommonGramsFilter(["the", "quick"]),
            new FlattenGraphFilter());

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "the quick fox"));
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "the_quick"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new PhraseQuery("body", "the", "quick", "fox"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Hunspell Stem Filter: Stemmed Term Matches Inflected Document")]
    public void HunspellStemFilter_StemmedTerm_MatchesInflectedDocument()
    {
        const string aff = """
SET UTF-8
PFX R Y 1
PFX R 0 re .
SFX D Y 1
SFX D 0 ing .
""";
        const string dic = """
1
play/RD
""";
        using var directory = new MMapDirectory(SubDir("hunspell_index"));
        var analyser = new Analyser(
            new Tokeniser(),
            new LowercaseFilter(),
            new HunspellStemFilter(HunspellDictionary.Parse(aff, dic)),
            new FlattenGraphFilter());

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "replaying"));
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "play"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Limit Token Count Filter: Drops Terms Beyond Limit")]
    public void LimitTokenCountFilter_DropsTermsBeyondLimit()
    {
        using var directory = new MMapDirectory(SubDir("limit_token_count"));
        var analyser = new Analyser(new Tokeniser(), new LowercaseFilter(), new LimitTokenCountFilter(2));

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "alpha beta gamma"));
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "alpha"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "beta"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "gamma"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }
}
