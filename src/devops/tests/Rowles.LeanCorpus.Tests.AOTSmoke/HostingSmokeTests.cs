using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Xunit;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

public sealed class HostingSmokeTests
{
    [Fact]
    [Trait("Area", "Index")]
    public async Task BoundSettingsOpenNamedIndexesThroughDependencyInjectionUnderNativeAot()
    {
        string root = RepositoryTemporaryStorage.NewPath("aot", "lc-aot-hosting-");
        try
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LeanCorpus:Defaults:Writer:DurableCommits"] = "false",
                ["LeanCorpus:Defaults:SearcherManager:RefreshInterval"] = "01:00:00",
                ["LeanCorpus:Indices:products:Path"] = Path.Combine(root, "products"),
                ["LeanCorpus:Indices:products:Creation"] = "CreateNew",
                ["LeanCorpus:Indices:products:Writer:IndexingConcurrency"] = "2",
                ["LeanCorpus:Indices:bad:Writer:MaxConcurrentFlushes"] = "0",
            }).Build();

            ServiceCollection collection = new();
            collection.AddLeanCorpusOptions(configuration.GetSection("LeanCorpus"));
            using ServiceProvider settings = collection.BuildServiceProvider();
            ILeanCorpusIndexOptionsCatalogue catalogue = settings.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();
            Assert.Throws<OptionsValidationException>(() => catalogue.Get("bad"));
            LeanCorpusIndexOptions products = catalogue.Get("products");
            Assert.Equal(2, products.CreateProfile().CreateWriterConfig().IndexingConcurrency);
            Assert.False(products.CreateProfile().CreateWriterConfig().DurableCommits);
            Assert.Equal(TimeSpan.FromHours(1), products.CreateProfile().CreateSearcherManagerConfig().RefreshInterval);

            LeanCorpusIndexReference index;
            await using (ServiceProvider services = new ServiceCollection()
                .AddLeanCorpus(indexes => indexes.Add("products", definition =>
                {
                    definition.Path = products.Path;
                    definition.Creation = products.Creation ?? LeanCorpusIndexCreation.OpenExisting;
                    definition.Profile = products.CreateProfile();
                }))
                .BuildServiceProvider())
            {
                index = await services.GetRequiredService<ILeanCorpusIndexProvider>().AcquireAsync("products", TestContext.Current.CancellationToken);
                using (LeanCorpusIndexOperation operation = index.EnterOperation())
                {
                    var document = new LeanDocument();
                    document.Add(new TextField("body", "native"));
                    await operation.Writer.AddDocumentAsync(document, TestContext.Current.CancellationToken);
                    operation.Commit(refresh: true);
                }

                using SearcherLease lease = index.AcquireSearcher();
                Assert.Equal(1, lease.Searcher.Search(new TermQuery("body", "native"), 10, TestContext.Current.CancellationToken).TotalHits);
            }

            Assert.Equal(LeanCorpusIndexState.Closed, index.GetDiagnostics().State);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
