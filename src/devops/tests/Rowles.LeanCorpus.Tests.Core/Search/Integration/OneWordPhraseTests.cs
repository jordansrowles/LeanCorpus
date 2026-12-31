using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>A phrase of one word is that word. An exact value is stored without positions, so it has to be found without them.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class OneWordPhraseTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory(DisplayName = "One-Word Phrase: Gives the documents and scores of its word, in text and in exact values")]
    [InlineData("body", "castle", 2)]
    [InlineData("code", "SW1A 1AA", 1)]
    [InlineData("code", "SW1A", 0)]
    public void OneWord_IsTheWord(string field, string word, int expected)
    {
        using var directory = Index();
        using var searcher = new IndexSearcher(directory);
        var term = new TermQuery(field, word) { Boost = 2.5f };

        foreach (PhraseQuery phrase in (PhraseQuery[])[new(field, word), new(field, 3, word), new(field, [word], [7], 1)])
        {
            phrase.Boost = 2.5f;
            TopDocs hits = searcher.Search(phrase, 10, Ct);

            Assert.Equal(expected, hits.TotalHits);
            Assert.Equal(searcher.Search(term, 10, Ct).ScoreDocs, hits.ScoreDocs);
            Assert.Equal(expected, searcher.Count(phrase));
            Assert.Equal(expected, searcher.Search(new BooleanQuery.Builder().Add(phrase, Occur.Must).Add(new MatchAllDocsQuery(), Occur.Must).Build(), 10, Ct).TotalHits);
        }
    }

    [Fact(DisplayName = "One-Word Phrase: Two words still need their positions")]
    public void TwoWords_StayAPhrase()
    {
        using var directory = Index();
        using var searcher = new IndexSearcher(directory);

        Assert.Equal(1, searcher.Search(new PhraseQuery("body", "old", "castle"), 10, Ct).TotalHits);
        Assert.Equal(0, searcher.Search(new PhraseQuery("body", "castle", "old"), 10, Ct).TotalHits);
        Assert.Equal(0, searcher.Search(new PhraseQuery("body"), 10, Ct).TotalHits);
    }

    private MMapDirectory Index()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        foreach ((string body, string code) in ((string, string)[])[("The old castle of Kent, a castle on a hill", "SW1A 1AA"), ("Castle Street", "LS1 4AP"), ("Leeds", "sw1a 1aa")])
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", body));
            document.Add(new StringField("code", code));
            writer.AddDocument(document);
        }
        writer.Commit();
        return directory;
    }
}
