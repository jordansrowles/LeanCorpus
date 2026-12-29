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
}
