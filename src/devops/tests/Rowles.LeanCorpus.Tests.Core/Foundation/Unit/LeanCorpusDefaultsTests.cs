using Rowles.LeanCorpus;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Core.Foundation.Unit;

/// <summary>Serialises tests that temporarily change process-wide defaults.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LeanCorpusDefaultsCollection
{
    public const string Name = "LeanCorpus defaults";
}

/// <summary>Verifies snapshot semantics for process-wide LeanCorpus defaults.</summary>
[Collection(LeanCorpusDefaultsCollection.Name)]
[Category(TestCategory.Unit)]
[Area(TestArea.Foundation)]
public sealed class LeanCorpusDefaultsTests
{
    [Fact(DisplayName = "LeanCorpus Defaults: Reset Restores The Built-In Durable Commits Default")]
    public void Reset_RestoresBuiltInDurableCommitsDefault()
    {
        RunWithRestoredTestPolicy(() =>
        {
            LeanCorpusDefaults.Configure(static options => options.IndexWriter.DurableCommits = false);
            Assert.False(new IndexWriterConfig().DurableCommits);
            LeanCorpusDefaults.Reset();
            Assert.True(new IndexWriterConfig().DurableCommits);
        });
    }

    [Fact(DisplayName = "LeanCorpus Defaults: Desktop Resource Defaults Remain Unchanged")]
    public void Reset_UsesDesktopResourceDefaults()
    {
        RunWithRestoredTestPolicy(() =>
        {
            LeanCorpusDefaults.Reset();
            var writer = new IndexWriterConfig();
            Assert.Equal(0, writer.IndexingConcurrency);
            Assert.Equal(512, writer.RamBufferSizeMB);
            Assert.Equal(256, writer.RamPerThreadHardLimitMB);
            Assert.Equal(10_000, writer.MaxBufferedDocs);
            Assert.Equal(20_000, writer.MaxQueuedDocs);
            Assert.Equal(512L * 1024 * 1024, writer.MaxQueuedBytes);
            var reader = new Rowles.LeanCorpus.Search.Searcher.IndexSearcherConfig();
            Assert.Equal(256, reader.MaxCachedSegmentReaders);
            Assert.Equal(256L * 1024 * 1024, reader.MaxCachedSegmentReaderBytes);
        });
    }

    [Fact(DisplayName = "LeanCorpus Defaults: Global Override Applies To New Configurations")]
    public void Configure_AppliesOverrideToNewConfigurations()
    {
        RunWithRestoredTestPolicy(() =>
        {
            LeanCorpusDefaults.Configure(static options => options.IndexWriter.DurableCommits = false);
            Assert.False(new IndexWriterConfig().DurableCommits);
        });
    }

    [Fact(DisplayName = "LeanCorpus Defaults: Explicit Configuration Wins")]
    public void ExplicitConfiguration_OverridesGlobalDefault()
    {
        RunWithRestoredTestPolicy(() =>
        {
            LeanCorpusDefaults.Configure(static options => options.IndexWriter.DurableCommits = false);
            Assert.True(new IndexWriterConfig { DurableCommits = true }.DurableCommits);
        });
    }

    [Fact(DisplayName = "LeanCorpus Defaults: Existing Configuration Is Unchanged")]
    public void Configure_DoesNotMutateExistingConfiguration()
    {
        RunWithRestoredTestPolicy(() =>
        {
            LeanCorpusDefaults.Reset();
            var before = new IndexWriterConfig();
            string settings = Settings(before);
            LeanCorpusDefaults.Configure(static options =>
            {
                options.IndexWriter.DurableCommits = false;
                options.IndexWriter.MaxBufferedDocs = 123;
                options.IndexWriter.RamBufferSizeMB = 7;
            });
            var after = new IndexWriterConfig();

            Assert.True(before.DurableCommits);
            Assert.False(after.DurableCommits);
            Assert.Equal(settings, Settings(before));
            Assert.Equal((123, 7d), (after.MaxBufferedDocs, after.RamBufferSizeMB));

            static string Settings(IndexWriterConfig config) => string.Join('\n', typeof(IndexWriterConfig).GetProperties()
                .Where(static property => property.PropertyType.IsValueType || property.PropertyType == typeof(string))
                .Select(property => $"{property.Name}: {property.GetValue(config)}"));
        });
    }

    [Fact(DisplayName = "LeanCorpus Defaults: Reset Restores Built-In Default")]
    public void Reset_RestoresBuiltInDefault()
    {
        RunWithRestoredTestPolicy(() =>
        {
            LeanCorpusDefaults.Configure(static options => options.IndexWriter.DurableCommits = false);
            Assert.False(new IndexWriterConfig().DurableCommits);
            LeanCorpusDefaults.Reset();
            Assert.True(new IndexWriterConfig().DurableCommits);
        });
    }

    [Fact(DisplayName = "LeanCorpus Defaults: Concurrent Publication Produces Complete Snapshots")]
    public void Configure_ConcurrentPublicationProducesCompleteSnapshots()
    {
        RunWithRestoredTestPolicy(() =>
        {
            LeanCorpusDefaults.Configure(static options => Publish(options, 1));
            Parallel.For(2, 2_000, static i =>
            {
                LeanCorpusDefaults.Configure(options => Publish(options, i));
                var config = new IndexWriterConfig();
                Assert.InRange(config.MaxBufferedDocs, 1, 2_000);
                Assert.Equal(config.MaxBufferedDocs * 3, config.MaxQueuedDocs);
            });
        });

        static void Publish(LeanCorpusDefaultOptions options, int value)
        {
            options.IndexWriter.MaxBufferedDocs = value;
            options.IndexWriter.MaxQueuedDocs = value * 3;
        }
    }

    private static void RunWithRestoredTestPolicy(Action action)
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
