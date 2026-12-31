using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Hosting;

/// <summary>A language has one lexicon for the life of the process, so each test here uses a language of its own.</summary>
public sealed class LexiconRegistrationTests : IDisposable
{
    private readonly RepositoryTemporaryDirectory _root = RepositoryTemporaryStorage.CreateDirectory("tests", "leancorpus-di-lexicon-");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task AnIndexUsesARegisteredLexiconAndLoadsItWhenItOpens()
    {
        int opened = 0;
        await using ServiceProvider services = new ServiceCollection()
            .AddLeanCorpusLexicon("zh", () =>
            {
                opened++;
                return new MemoryStream("狐狸 5\n懒惰 5\n"u8.ToArray());
            }, "di-fixture-zh")
            .AddLeanCorpus(indexes => indexes.Add("news", definition =>
            {
                definition.Path = Path.Combine(_root.Path, "news");
                definition.Creation = LeanCorpusIndexCreation.OpenOrCreate;
                definition.ConfigureWriter(config => config.DefaultAnalyser = AnalyserFactory.Create("zh"));
            }))
            .BuildServiceProvider();
        Assert.Null(AnalyserFactory.GetLexicon("zh"));

        var provider = services.GetRequiredService<ILeanCorpusIndexProvider>();
        Assert.Equal("di-fixture-zh", AnalyserFactory.GetLexicon("zh")!.Identity);
        Assert.Equal(0, opened);

        LeanCorpusIndexReference news = await provider.AcquireAsync("news", Ct);
        using (LeanCorpusIndexOperation operation = news.EnterOperation())
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "狐狸懒惰"));
            operation.Writer.AddDocument(document);
            operation.Commit(refresh: true);
        }

        using SearcherLease lease = news.AcquireSearcher();
        Assert.Equal(1, lease.Searcher.Search(new TermQuery("body", "狐狸"), 1, Ct).TotalHits);
        Assert.Equal(1, opened);
    }

    [Fact]
    public void TheLastLexiconRegisteredForALanguageIsUsed()
    {
        using ServiceProvider services = new ServiceCollection()
            .AddLeanCorpusLexicon("th", static () => throw new IOException("The replaced lexicon was opened."), "replaced")
            .AddLeanCorpusLexicon(LanguageLexicon.FromStream("th", static () => new MemoryStream("ไทย\n"u8.ToArray()), "chosen"))
            .BuildServiceProvider();

        services.GetRequiredService<ILeanCorpusIndexFactory>();

        Assert.Equal("chosen", AnalyserFactory.GetLexicon("th")!.Identity);
        // Another host in the process can use the same lexicon, and not a different one.
        using ServiceProvider same = new ServiceCollection().AddLeanCorpusLexicon("th", static () => Stream.Null, "chosen").BuildServiceProvider();
        same.GetRequiredService<ILeanCorpusIndexFactory>();
        using ServiceProvider other = new ServiceCollection().AddLeanCorpusLexicon("th", static () => Stream.Null, "different").BuildServiceProvider();
        Assert.Contains("chosen", Assert.Throws<InvalidOperationException>(() => other.GetRequiredService<ILeanCorpusIndexFactory>()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALanguageThatTakesNoLexiconIsRefusedAtRegistration() =>
        Assert.Throws<NotSupportedException>(() => new ServiceCollection().AddLeanCorpusLexicon("en", static () => Stream.Null, "words"));
}
