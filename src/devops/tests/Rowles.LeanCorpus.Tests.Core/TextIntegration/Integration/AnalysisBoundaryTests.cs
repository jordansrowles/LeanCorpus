namespace Rowles.LeanCorpus.Tests.Core.TextIntegration.Integration;

[Category(TestCategory.Integration)]
[Area(TestArea.TextIntegration)]
public sealed class AnalysisBoundaryTests
{
    [Fact]
    public void StandardAnalyser_produces_terms_consumable_by_LeanCorpus()
    {
        var analyser = new StandardAnalyser();
        var sink = new MaterialisingTokenSink();

        analyser.Analyse("The QUICK fox", sink);

        Assert.Equal(["quick", "fox"], sink.Tokens.Select(static token => token.Text));
        using var directory = new Rowles.LeanCorpus.Store.MMapDirectory(Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.NewPath("tests", "analysis-boundary-"));
        using (var writer = new Rowles.LeanCorpus.Index.Indexer.IndexWriter(directory, new Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            var document = new Rowles.LeanCorpus.Document.LeanDocument();
            document.Add(new TextField("body", "The QUICK fox"));
            writer.AddDocument(document);
            writer.Commit();
        }
        using var searcher = new IndexSearcher(directory);
        Assert.All(sink.Tokens, token => Assert.Equal(1, searcher.Count(new TermQuery("body", token.Text))));
        Assert.Equal(0, searcher.Count(new TermQuery("body", "QUICK")));
    }
    [Theory]
    [InlineData("北京", "travel")]
    [InlineData("手機", "travel")]
    [InlineData("大韓", "country")]
    [InlineData("大韓民國", "country")]
    [InlineData("대한민국", "country")]
    [InlineData("漢字", "script")]
    public void Korean_FindsIdeographsWrittenDirectlyAfterAWord(string query, string expected)
    {
        var analyser = AnalyserFactory.Create("ko");
        using var directory = new Rowles.LeanCorpus.Store.MMapDirectory(Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.NewPath("tests", "analysis-korean-"));
        using (var writer = new Rowles.LeanCorpus.Index.Indexer.IndexWriter(directory, new Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            foreach (var (id, body) in new[] { ("travel", "2024年北京 여행에 iPhone手機를"), ("country", "대한민국大韓民國 서울"), ("script", "한자漢字 수업"), ("none", "런던 여행 2024") })
            {
                var document = new Rowles.LeanCorpus.Document.LeanDocument();
                document.Add(new StringField("id", id));
                document.Add(new TextField("body", body));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var hits = searcher.Search(new Rowles.LeanCorpus.Search.Parsing.QueryParser("body", analyser).Parse(query), 10, TestContext.Current.CancellationToken);

        Assert.Equal([expected], hits.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]));
    }
}
