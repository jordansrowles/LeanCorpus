namespace Rowles.LeanCorpus.Tests.Core.Foundation.Unit;

/// <summary>Verifies per-instance configuration profiles are isolated from each other and from process defaults.</summary>
[Collection(LeanCorpusDefaultsCollection.Name)]
[Category(TestCategory.Unit)]
[Area(TestArea.Foundation)]
public sealed class LeanCorpusConfigurationProfileTests
{
    [Fact]
    public void ProfilesCreateIndependentConfigurationsWithoutChangingProcessDefaults()
    {
        RunWithRestoredDefaults(() =>
        {
            var writerBefore = new IndexWriterConfig();
            var managerBefore = new SearcherManagerConfig();
            LeanCorpusConfigurationProfile shared = LeanCorpusConfigurationProfile.Create(options =>
            {
                options.IndexWriter.RamBufferSizeMB = 96;
                options.SearcherManager.RefreshInterval = TimeSpan.FromSeconds(5);
            });
            LeanCorpusConfigurationProfile products = shared.With(options => options.IndexWriter.IndexingConcurrency = 4);
            LeanCorpusConfigurationProfile audit = shared.With(options => options.IndexWriter.DurableCommits = false);

            Assert.Equal(96, products.CreateWriterConfig().RamBufferSizeMB);
            Assert.Equal(4, products.CreateWriterConfig().IndexingConcurrency);
            Assert.True(products.CreateWriterConfig().DurableCommits);
            Assert.False(audit.CreateWriterConfig().DurableCommits);
            Assert.NotEqual(4, audit.CreateWriterConfig().IndexingConcurrency);
            Assert.Equal(TimeSpan.FromSeconds(5), audit.CreateSearcherManagerConfig().RefreshInterval);

            // Nothing was published process-wide.
            var writerAfter = new IndexWriterConfig();
            Assert.Equal((writerBefore.RamBufferSizeMB, writerBefore.IndexingConcurrency, writerBefore.DurableCommits),
                (writerAfter.RamBufferSizeMB, writerAfter.IndexingConcurrency, writerAfter.DurableCommits));
            Assert.Equal(managerBefore.RefreshInterval, new SearcherManagerConfig().RefreshInterval);
            Assert.NotEqual(96, writerAfter.RamBufferSizeMB);
        });
    }

    [Fact]
    public void BuiltInIgnoresProcessDefaultsWhileCaptureFollowsThem()
    {
        RunWithRestoredDefaults(() =>
        {
            LeanCorpusDefaults.Configure(static options => options.IndexWriter.DurableCommits = false);
            Assert.True(LeanCorpusConfigurationProfile.BuiltIn.CreateWriterConfig().DurableCommits);
            LeanCorpusConfigurationProfile captured = LeanCorpusConfigurationProfile.CaptureProcessDefaults();
            Assert.False(captured.CreateWriterConfig().DurableCommits);

            // A capture is a snapshot: later process-wide changes do not reach it.
            LeanCorpusDefaults.Reset();
            Assert.False(captured.CreateWriterConfig().DurableCommits);
        });
    }

    [Fact]
    public void FactoriesRunForEachConfigurationSoNothingIsShared()
    {
        int created = 0;
        LeanCorpusConfigurationProfile profile = LeanCorpusConfigurationProfile.Create(options =>
            options.IndexWriter.MergePolicyFactory = () =>
            {
                created++;
                return new TieredMergePolicy(4);
            });

        IndexWriterConfig first = profile.CreateWriterConfig();
        IndexWriterConfig second = profile.CreateWriterConfig();
        Assert.NotSame(first.MergePolicy, second.MergePolicy);
        Assert.True(created >= 2);
    }

    [Fact]
    public void InvalidSettingsAreRejectedWhenTheProfileIsCreated()
    {
        Assert.ThrowsAny<ArgumentException>(() => LeanCorpusConfigurationProfile.Create(static options => options.IndexWriter.MaxConcurrentFlushes = 0));
        Assert.ThrowsAny<ArgumentException>(() => LeanCorpusConfigurationProfile.BuiltIn.With(static options => options.SearcherManager.RefreshInterval = TimeSpan.Zero));

        // The same rules are available directly on the configurations.
        Assert.ThrowsAny<ArgumentException>(() => new IndexWriterConfig { MaxConcurrentFlushes = 0 }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new SearcherManagerConfig { RefreshInterval = TimeSpan.Zero }.Validate());
        new IndexWriterConfig().Validate();
        new IndexSearcherConfig().Validate();
    }

    private static void RunWithRestoredDefaults(Action action)
    {
        var snapshot = LeanCorpusDefaults.CaptureSnapshotForTests();
        try
        {
            action();
        }
        finally
        {
            LeanCorpusDefaults.RestoreSnapshotForTests(snapshot);
        }
    }
}
