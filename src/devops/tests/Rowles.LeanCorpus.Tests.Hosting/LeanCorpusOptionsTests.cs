using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Hosting;

public sealed class LeanCorpusOptionsTests
{
    [Fact]
    public void NamedIndexesInheritDefaultsAndOverrideIndependently()
    {
        using ServiceProvider services = Build(new Dictionary<string, string?>
        {
            ["LeanCorpus:Defaults:Writer:RamBufferSizeMB"] = "96",
            ["LeanCorpus:Defaults:Writer:DurableCommits"] = "false",
            ["LeanCorpus:Defaults:SearcherManager:RefreshInterval"] = "00:00:02",
            ["LeanCorpus:Indices:products:Path"] = "data/products",
            ["LeanCorpus:Indices:products:Writer:IndexingConcurrency"] = "3",
            ["LeanCorpus:Indices:products:Writer:Hnsw:M"] = "24",
            ["LeanCorpus:Indices:products:Searcher:QueryCacheMaxEntries"] = "2048",
            ["LeanCorpus:Indices:audit:Path"] = "data/audit",
            ["LeanCorpus:Indices:audit:OpenMode"] = "ReadOnly",
            ["LeanCorpus:Indices:audit:Writer:RamBufferSizeMB"] = "16",
            ["LeanCorpus:Indices:audit:Searcher:EnableQueryCache"] = "false",
        });
        ILeanCorpusIndexOptionsCatalogue catalogue = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();
        Assert.Equal(["audit", "products"], catalogue.IndexNames);

        LeanCorpusIndexOptions products = catalogue.Get("products");
        LeanCorpusIndexOptions audit = services.GetRequiredService<IOptionsMonitor<LeanCorpusIndexOptions>>().Get("audit");
        Assert.Equal("data/products", products.Path);
        Assert.Null(products.OpenMode);
        Assert.Equal(LeanCorpusIndexOpenMode.ReadOnly, audit.OpenMode);

        IndexWriterConfig productsWriter = products.CreateProfile().CreateWriterConfig();
        IndexWriterConfig auditWriter = audit.CreateProfile().CreateWriterConfig();
        Assert.Equal(96, productsWriter.RamBufferSizeMB);
        Assert.Equal(3, productsWriter.IndexingConcurrency);
        Assert.False(productsWriter.DurableCommits);
        Assert.Equal(16, auditWriter.RamBufferSizeMB);
        Assert.NotEqual(3, auditWriter.IndexingConcurrency);
        Assert.Equal(TimeSpan.FromSeconds(2), audit.CreateProfile().CreateSearcherManagerConfig().RefreshInterval);

        LeanCorpusIndexOpenOptions open = audit.CreateOpenOptions();
        Assert.Equal(LeanCorpusIndexOpenMode.ReadOnly, open.Mode);
        Assert.Equal(LeanCorpusIndexCreation.OpenExisting, open.Creation);
        Assert.Null(open.WriterConfig);

        // Process-wide defaults are untouched.
        Assert.NotEqual(96, new IndexWriterConfig().RamBufferSizeMB);
    }

    [Fact]
    public void InvalidSettingsFailWithTheirConfigurationPath()
    {
        using ServiceProvider services = Build(new Dictionary<string, string?>
        {
            ["LeanCorpus:Indices:bad:Writer:MaxConcurrentFlushes"] = "0",
            ["LeanCorpus:Indices:typo:Writer:RamBufferSizeMb2"] = "64",
            ["LeanCorpus:Indices:number:Writer:IndexingConcurrency"] = "many",
            ["LeanCorpus:Indices:mode:OpenMode"] = "Sometimes",
            ["LeanCorpus:Indices:good:Path"] = "data/good",
        });
        ILeanCorpusIndexOptionsCatalogue catalogue = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();

        OptionsValidationException invalid = Assert.Throws<OptionsValidationException>(() => catalogue.Get("bad"));
        Assert.Contains("LeanCorpus:Indices:bad", invalid.Message, StringComparison.Ordinal);
        OptionsValidationException unknown = Assert.Throws<OptionsValidationException>(() => catalogue.Get("Good"));
        Assert.Contains("not declared", unknown.Message, StringComparison.Ordinal);
        Assert.Contains("RamBufferSizeMb2", Assert.Throws<InvalidOperationException>(() => catalogue.Get("typo")).Message, StringComparison.Ordinal);
        Assert.Contains("LeanCorpus:Indices:number:Writer:IndexingConcurrency", Assert.Throws<InvalidOperationException>(() => catalogue.Get("number")).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => catalogue.Get("mode"));
        Assert.Equal("data/good", catalogue.Get("good").Path);
    }

    [Fact]
    public void DefaultsCannotNameADirectory()
    {
        using ServiceProvider services = Build(new Dictionary<string, string?>
        {
            ["LeanCorpus:Defaults:Path"] = "data/shared",
            ["LeanCorpus:Indices:products:Writer:IndexingConcurrency"] = "2",
        });
        OptionsValidationException failure = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>().Get("products"));
        Assert.Contains("LeanCorpus:Defaults:Path", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCatalogueReadsReloadedConfiguration()
    {
        var source = new Dictionary<string, string?> { ["LeanCorpus:Indices:one:Writer:IndexingConcurrency"] = "2" };
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(source).Build();
        using ServiceProvider services = new ServiceCollection()
            .AddLeanCorpusOptions(configuration.GetSection("LeanCorpus"))
            .BuildServiceProvider();
        ILeanCorpusIndexOptionsCatalogue catalogue = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();
        LeanCorpusIndexOptions before = catalogue.Get("one");

        configuration["LeanCorpus:Indices:one:Writer:IndexingConcurrency"] = "5";
        configuration["LeanCorpus:Indices:two:Writer:IndexingConcurrency"] = "6";
        configuration.Reload();

        Assert.Equal(2, before.Writer.IndexingConcurrency);
        Assert.Equal(5, catalogue.Get("one").Writer.IndexingConcurrency);
        Assert.Equal(["one", "two"], catalogue.IndexNames);
        Assert.Equal(6, catalogue.Get("two").Writer.IndexingConcurrency);
    }

    [Fact]
    public void ApplicationConfigurationAppliesAfterBinding()
    {
        ServiceCollection collection = new();
        collection.AddLeanCorpusOptions(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LeanCorpus:Indices:products:Path"] = "configured",
        }).Build().GetSection("LeanCorpus"));
        collection.Configure<LeanCorpusIndexOptions>("products", static options => options.Path = "from-code");
        using ServiceProvider services = collection.BuildServiceProvider();
        Assert.Equal("from-code", services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>().Get("products").Path);
    }

    private static ServiceProvider Build(Dictionary<string, string?> values)
        => new ServiceCollection()
            .AddLeanCorpusOptions(new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("LeanCorpus"))
            .BuildServiceProvider();
}
