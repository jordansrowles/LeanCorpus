using Rowles.LeanCorpus.Search.Searcher;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Hosting;

public sealed class LeanCorpusOptionsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BindingAtTheConfigurationRootReportsRelativePaths(bool emptySection)
    {
        string prefix = emptySection ? ":" : string.Empty;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [prefix + "Defaults:Path"] = "forbidden",
            [prefix + "Indices:bad:Writer:MaxConcurrentFlushes"] = "0",
        }).Build();
        IConfiguration root = emptySection ? configuration.GetSection(string.Empty) : configuration;
        using var services = new ServiceCollection().AddLeanCorpusOptions(root).BuildServiceProvider();
        var catalogue = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();
        var error = Assert.Throws<OptionsValidationException>(() => catalogue.Get("bad"));
        Assert.Contains(error.Failures, message => message.StartsWith("Defaults:Path ", StringComparison.Ordinal));
        Assert.Contains(error.Failures, message => message.StartsWith("Indices:bad:", StringComparison.Ordinal));
    }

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
        Assert.Equal(24, productsWriter.HnswBuildConfig.M);
        Assert.Equal(2048, products.CreateProfile().CreateSearcherConfig().QueryCacheMaxEntries);
        Assert.False(audit.CreateProfile().CreateSearcherConfig().EnableQueryCache);
        Assert.False(productsWriter.DurableCommits);
        Assert.Equal(16, auditWriter.RamBufferSizeMB);
        Assert.False(auditWriter.DurableCommits);
        var untouched = new IndexWriterConfig();
        Assert.Equal((untouched.IndexingConcurrency, untouched.HnswBuildConfig.M), (auditWriter.IndexingConcurrency, auditWriter.HnswBuildConfig.M));
        Assert.Equal(new IndexSearcherConfig().QueryCacheMaxEntries, audit.CreateProfile().CreateSearcherConfig().QueryCacheMaxEntries);
        Assert.Equal(new IndexSearcherConfig().EnableQueryCache, products.CreateProfile().CreateSearcherConfig().EnableQueryCache);
        Assert.Equal(TimeSpan.FromSeconds(2), products.CreateProfile().CreateSearcherManagerConfig().RefreshInterval);
        Assert.Equal(TimeSpan.FromSeconds(2), audit.CreateProfile().CreateSearcherManagerConfig().RefreshInterval);

        LeanCorpusIndexOpenOptions open = audit.CreateOpenOptions();
        Assert.Equal(LeanCorpusIndexOpenMode.ReadOnly, open.Mode);
        Assert.Equal(LeanCorpusIndexCreation.OpenExisting, open.Creation);
        Assert.Null(open.WriterConfig);

        // Process-wide defaults are untouched.
        Assert.NotEqual(96, new IndexWriterConfig().RamBufferSizeMB);
    }

    [Fact]
    public void NamedSettingsReachTheWriterConfiguration()
    {
        using ServiceProvider services = Build(new Dictionary<string, string?>
        {
            ["LeanCorpus:Indices:one:Creation"] = "OpenOrCreate",
            ["LeanCorpus:Indices:one:Writer:RamBufferSizeMB"] = "92.5",
            ["LeanCorpus:Indices:one:Writer:RamPerThreadHardLimitMB"] = "128.5",
            ["LeanCorpus:Indices:one:Writer:IndexingConcurrency"] = "3",
            ["LeanCorpus:Indices:one:Writer:MaxConcurrentFlushes"] = "2",
            ["LeanCorpus:Indices:one:Writer:MaxBufferedDocs"] = "701",
            ["LeanCorpus:Indices:one:Writer:MaxQueuedDocs"] = "900",
            ["LeanCorpus:Indices:one:Writer:MaxQueuedBytes"] = "10000000",
            ["LeanCorpus:Indices:one:Writer:StorePayloads"] = "true",
            ["LeanCorpus:Indices:one:Writer:StoreTermVectors"] = "true",
            ["LeanCorpus:Indices:one:Writer:UseCompoundFile"] = "true",
            ["LeanCorpus:Indices:one:Writer:DurableCommits"] = "false",
            ["LeanCorpus:Indices:one:Writer:CompressionPolicy"] = "None",
            ["LeanCorpus:Indices:one:Writer:StoredFieldBlockSize"] = "8",
            ["LeanCorpus:Indices:one:Writer:PostingsSkipInterval"] = "64",
            ["LeanCorpus:Indices:one:Writer:BKDMaxLeafSize"] = "128",
            ["LeanCorpus:Indices:one:Writer:AnalyserInternCacheSize"] = "77",
            ["LeanCorpus:Indices:one:Writer:MaxTokensPerDocument"] = "1200",
            ["LeanCorpus:Indices:one:Writer:RepeatedValuePositionGap"] = "0",
            ["LeanCorpus:Indices:one:Writer:TokenBudgetPolicy"] = "Reject",
            ["LeanCorpus:Indices:one:Writer:MergeThreshold"] = "7",
            ["LeanCorpus:Indices:one:Writer:MergeThrottleSegments"] = "11",
            ["LeanCorpus:Indices:one:Writer:MaxConcurrentMerges"] = "4",
            ["LeanCorpus:Indices:one:Writer:MaxPendingMergeBytes"] = "9000000",
            ["LeanCorpus:Indices:one:Writer:NormaliseVectors"] = "false",
            ["LeanCorpus:Indices:one:Writer:VectorQuantisation"] = "None",
            ["LeanCorpus:Indices:one:Writer:BuildHnswOnFlush"] = "true",
            ["LeanCorpus:Indices:one:Writer:HnswSeed"] = "345",
            ["LeanCorpus:Indices:one:Writer:SoftDeletesEnabled"] = "true",
            ["LeanCorpus:Indices:one:Writer:SoftDeleteRetentionSeconds"] = "1800.5",
            ["LeanCorpus:Indices:one:Writer:Hnsw:M"] = "25",
            ["LeanCorpus:Indices:one:Writer:Hnsw:EfConstruction"] = "142",
            ["LeanCorpus:Indices:one:Writer:Hnsw:M0"] = "55",
        });
        var options = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>().Get("one");
        LeanCorpusIndexOpenOptions open = options.CreateOpenOptions();
        Assert.Equal(LeanCorpusIndexOpenMode.ReadWrite, open.Mode);
        Assert.Equal(LeanCorpusIndexCreation.OpenOrCreate, open.Creation);
        IndexWriterConfig writer = Assert.IsType<IndexWriterConfig>(open.WriterConfig);
        Assert.Equal(92.5, writer.RamBufferSizeMB);
        Assert.Equal(128.5, writer.RamPerThreadHardLimitMB);
        Assert.Equal(3, writer.IndexingConcurrency);
        Assert.Equal(2, writer.MaxConcurrentFlushes);
        Assert.Equal(701, writer.MaxBufferedDocs);
        Assert.Equal(900, writer.MaxQueuedDocs);
        Assert.Equal(10000000L, writer.MaxQueuedBytes);
        Assert.True(writer.StorePayloads);
        Assert.True(writer.StoreTermVectors);
        Assert.True(writer.UseCompoundFile);
        Assert.False(writer.DurableCommits);
        Assert.Equal(FieldCompressionPolicy.None, writer.CompressionPolicy);
        Assert.Equal(8, writer.StoredFieldBlockSize);
#pragma warning disable CS0618 // The ignored setting must stay accepted until 5.0.
        Assert.Equal(64, writer.PostingsSkipInterval);
#pragma warning restore CS0618
        Assert.Equal(128, writer.BKDMaxLeafSize);
#pragma warning disable CS0618 // The ignored setting must stay accepted until 5.0.
        Assert.Equal(77, writer.AnalyserInternCacheSize);
#pragma warning restore CS0618
        Assert.Equal(1200, writer.MaxTokensPerDocument);
        Assert.Equal(0, writer.RepeatedValuePositionGap);
        Assert.Equal(TokenBudgetPolicy.Reject, writer.TokenBudgetPolicy);
        Assert.Equal(7, writer.MergeThreshold);
        Assert.Equal(11, writer.MergeThrottleSegments);
        Assert.Equal(4, writer.MaxConcurrentMerges);
        Assert.Equal(9000000L, writer.MaxPendingMergeBytes);
        Assert.False(writer.NormaliseVectors);
        Assert.Equal(VectorQuantisation.None, writer.VectorQuantisation);
        Assert.True(writer.BuildHnswOnFlush);
        Assert.Equal(345L, writer.HnswSeed);
        Assert.True(writer.SoftDeletesEnabled);
        Assert.Equal(1800.5, writer.SoftDeleteRetentionSeconds);
        Assert.Equal(25, writer.HnswBuildConfig.M);
        Assert.Equal(142, writer.HnswBuildConfig.EfConstruction);
        Assert.Equal(55, writer.HnswBuildConfig.M0);
    }

    [Fact]
    public void NamedSettingsReachTheSearchAndMappingConfiguration()
    {
        using ServiceProvider services = Build(new Dictionary<string, string?>
        {
            ["LeanCorpus:Indices:one:Searcher:ParallelSearch"] = "true",
            ["LeanCorpus:Indices:one:Searcher:MaxConcurrency"] = "3",
            ["LeanCorpus:Indices:one:Searcher:EnableBlockMaxWand"] = "true",
            ["LeanCorpus:Indices:one:Searcher:FileCheckMode"] = "OnOpen",
            ["LeanCorpus:Indices:one:Searcher:FileCheckMegabytesPerSecond"] = "55",
            ["LeanCorpus:Indices:one:Searcher:DamagedFilePolicy"] = "FailSearches",
            ["LeanCorpus:Indices:one:Searcher:MaxCachedSegmentReaders"] = "44",
            ["LeanCorpus:Indices:one:Searcher:MaxCachedSegmentReaderBytes"] = "7000000",
            ["LeanCorpus:Indices:one:Searcher:EnableQueryCache"] = "true",
            ["LeanCorpus:Indices:one:Searcher:QueryCacheMaxEntries"] = "321",
            ["LeanCorpus:Indices:one:Search:MaxResultBytes"] = "5000000",
            ["LeanCorpus:Indices:one:Search:Hnsw:Ef"] = "84",
            ["LeanCorpus:Indices:one:Search:Hnsw:MaxPostFilterRetries"] = "5",
            ["LeanCorpus:Indices:one:JsonMapping:FieldNameSeparator"] = "__",
            ["LeanCorpus:Indices:one:JsonMapping:MaxDepth"] = "12",
            ["LeanCorpus:Indices:one:JsonMapping:StringFieldMaxLength"] = "421",
        });
        var options = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>().Get("one");
        LeanCorpusConfigurationProfile profile = options.CreateProfile();
        var searcher = profile.CreateSearcherConfig();
        var search = profile.CreateSearchOptions();
        var hnsw = profile.CreateHnswSearchOptions();
        var mapping = profile.CreateJsonMappingOptions();
        Assert.True(searcher.ParallelSearch);
        Assert.Equal(3, searcher.MaxConcurrency);
        Assert.True(searcher.EnableBlockMaxWand);
        Assert.Equal(Rowles.LeanCorpus.Index.FileCheckMode.OnOpen, searcher.FileCheckMode);
        Assert.Equal(55, searcher.FileCheckMegabytesPerSecond);
        Assert.Equal(Rowles.LeanCorpus.Index.DamagedFilePolicy.FailSearches, searcher.DamagedFilePolicy);
        Assert.Equal(44, searcher.MaxCachedSegmentReaders);
        Assert.Equal(7000000L, searcher.MaxCachedSegmentReaderBytes);
        Assert.True(searcher.EnableQueryCache);
        Assert.Equal(321, searcher.QueryCacheMaxEntries);
        Assert.Equal(5000000L, search.MaxResultBytes);
        Assert.Equal(84, hnsw.Ef);
        Assert.Equal(5, hnsw.MaxPostFilterRetries);
        Assert.Equal("__", mapping.FieldNameSeparator);
        Assert.Equal(12, mapping.MaxDepth);
        Assert.Equal(421, mapping.StringFieldMaxLength);
    }

    [Theory]
    [InlineData("Writer:MergeThreshold", "1")]
    [InlineData("Writer:MaxQueuedBytes", "-1")]
    [InlineData("Writer:Hnsw:M", "101")]
    [InlineData("Searcher:MaxCachedSegmentReaders", "-1")]
    [InlineData("JsonMapping:MaxDepth", "-1")]
    [InlineData("Writer:VectorQuantisation", "Int8")]
    public void InvalidOverridesIdentifyTheNamedIndex(string key, string value)
    {
        using ServiceProvider services = Build(new Dictionary<string, string?>
        {
            [$"LeanCorpus:Indices:one:{key}"] = value,
            ["LeanCorpus:Indices:two:Writer:MaxQueuedDocs"] = "27",
        });
        var catalogue = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();
        var error = Assert.Throws<OptionsValidationException>(() => catalogue.Get("one"));
        Assert.Contains("LeanCorpus:Indices:one", error.Message, StringComparison.Ordinal);
        // A valid index beside it is unaffected.
        Assert.Equal(27, catalogue.Get("two").Writer.MaxQueuedDocs);
    }

    [Fact]
    public void UnnamedConfigurationAppliesOnlyDefaultsAndPreservesCodeSettings()
    {
        using var services = Build(new Dictionary<string, string?>
        {
            ["LeanCorpus:Defaults:Writer:MaxQueuedDocs"] = "900",
            ["LeanCorpus:Indices:one:Writer:MaxQueuedDocs"] = "27",
            ["LeanCorpus:Indices:one:Path"] = "data/one",
        });
        var options = new LeanCorpusIndexOptions();
        options.Writer.IndexingConcurrency = 5;
        services.GetRequiredService<IConfigureOptions<LeanCorpusIndexOptions>>().Configure(options);
        Assert.Null(options.Path);
        Assert.Equal(900, options.Writer.MaxQueuedDocs);
        Assert.Equal(5, options.Writer.IndexingConcurrency);
    }

    [Fact]
    public void UnsetValuesKeepTheSuppliedProfileAndExplicitZeroOverridesIt()
    {
        using var services = Build(new Dictionary<string, string?>
        {
            ["LeanCorpus:Defaults:Writer:MaxQueuedDocs"] = "950",
            ["LeanCorpus:Indices:one:JsonMapping:MaxDepth"] = "0",
        });
        var baseline = LeanCorpusConfigurationProfile.Create(defaults => defaults.IndexWriter.RamBufferSizeMB = 73);
        var defaults = services.GetRequiredService<IOptions<LeanCorpusIndexOptions>>().Value;
        var named = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>().Get("one");
        var profile = named.CreateProfile(baseline);
        Assert.Equal(950, defaults.Writer.MaxQueuedDocs);
        Assert.Null(defaults.JsonMapping.MaxDepth);
        Assert.Equal(950, profile.CreateWriterConfig().MaxQueuedDocs);
        Assert.Equal(73, profile.CreateWriterConfig().RamBufferSizeMB);
        Assert.Equal(0, profile.CreateJsonMappingOptions().MaxDepth);
        Assert.NotEqual(0, baseline.CreateJsonMappingOptions().MaxDepth);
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

        var monitor = services.GetRequiredService<IOptionsMonitor<LeanCorpusIndexOptions>>();
        var original = monitor.Get("one");
        var notifications = new List<int?>();
        using var subscription = monitor.OnChange((settings, name) =>
        {
            if (name == "one")
                notifications.Add(settings.Writer.IndexingConcurrency);
        });

        configuration["LeanCorpus:Indices:one:Writer:IndexingConcurrency"] = "5";
        configuration["LeanCorpus:Indices:two:Writer:IndexingConcurrency"] = "6";
        configuration["LeanCorpus:Indices:one:Path"] = "data/moved";
        configuration["LeanCorpus:Indices:one:Searcher:QueryCacheMaxEntries"] = "77";
        configuration["LeanCorpus:Defaults:SearcherManager:RefreshInterval"] = "00:00:09";
        configuration.Reload();

        Assert.Equal([5], notifications);
        Assert.Equal(2, original.Writer.IndexingConcurrency);
        Assert.Equal(5, monitor.Get("one").Writer.IndexingConcurrency);
        Assert.Equal(2, before.Writer.IndexingConcurrency);
        Assert.Equal(5, catalogue.Get("one").Writer.IndexingConcurrency);
        Assert.Equal(["one", "two"], catalogue.IndexNames);
        Assert.Equal(6, catalogue.Get("two").Writer.IndexingConcurrency);
        LeanCorpusIndexOptions after = catalogue.Get("one");
        Assert.NotEqual("data/moved", before.Path);
        Assert.Equal("data/moved", after.Path);
        Assert.Equal(77, after.CreateProfile().CreateSearcherConfig().QueryCacheMaxEntries);
        Assert.Equal(TimeSpan.FromSeconds(9), after.CreateProfile().CreateSearcherManagerConfig().RefreshInterval);
    }

    [Fact]
    public async Task ReloadChangesTheNextOpenAndLeavesTheCurrentWriterUsable()
    {
        using var root = RepositoryTemporaryStorage.CreateDirectory("tests", "options-reload-");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LeanCorpus:Indices:one:Path"] = Path.Combine(root.Path, "one"),
            ["LeanCorpus:Indices:one:Creation"] = "CreateNew",
        }).Build();
        using var services = new ServiceCollection().AddLeanCorpusOptions(configuration.GetSection("LeanCorpus"))
            .BuildServiceProvider();
        var catalogue = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();
        var original = catalogue.Get("one");
        await using (var index = LeanCorpusIndexHandle.Open(original.Path!, original.CreateOpenOptions()))
        {
            configuration["LeanCorpus:Indices:one:OpenMode"] = "ReadOnly";
            configuration["LeanCorpus:Indices:one:Creation"] = "OpenExisting";
            configuration.Reload();
            Assert.Equal(LeanCorpusIndexOpenMode.ReadOnly, catalogue.Get("one").OpenMode);
            using var operation = index.EnterOperation();
            Assert.NotNull(operation.Writer);
            operation.Commit();
        }

        var reloaded = catalogue.Get("one");
        await using var reader = LeanCorpusIndexHandle.Open(reloaded.Path!, reloaded.CreateOpenOptions());
        using var read = reader.EnterOperation();
        Assert.Throws<InvalidOperationException>(() => read.Writer);
    }

    [Fact]
    public void ApplicationConfigurationAppliesAfterBinding()
    {
        ServiceCollection collection = new();
        collection.AddLeanCorpusOptions(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LeanCorpus:Indices:products:Path"] = "configured",
            ["LeanCorpus:Indices:products:Writer:IndexingConcurrency"] = "3",
            ["LeanCorpus:Indices:products:Writer:RamBufferSizeMB"] = "16",
        }).Build().GetSection("LeanCorpus"));
        collection.Configure<LeanCorpusIndexOptions>("products", static options =>
        {
            // The bound values are there already.
            Assert.Equal(("configured", 3), (options.Path, options.Writer.IndexingConcurrency));
            options.Path = "from-code";
            options.Writer.IndexingConcurrency = 4;
        });
        using ServiceProvider services = collection.BuildServiceProvider();
        LeanCorpusIndexOptions products = services.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>().Get("products");
        Assert.Equal("from-code", products.Path);
        IndexWriterConfig writer = products.CreateProfile().CreateWriterConfig();
        Assert.Equal((4, 16d), (writer.IndexingConcurrency, writer.RamBufferSizeMB));
    }

    private static ServiceProvider Build(Dictionary<string, string?> values)
        => new ServiceCollection()
            .AddLeanCorpusOptions(new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("LeanCorpus"))
            .BuildServiceProvider();
}
