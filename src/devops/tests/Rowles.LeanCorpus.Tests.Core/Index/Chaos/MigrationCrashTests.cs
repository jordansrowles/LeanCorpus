using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Fixtures;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos;

/// <summary>Stops a migration at every file operation, loses what was not flushed, and migrates again.</summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class MigrationCrashTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    private const int Documents = 3;

    [Theory(DisplayName = "Migration crash: An index survives a stop at any file operation, and migrates afterwards")]
    [InlineData(PowerLossMode.Normal, false)]
    [InlineData(PowerLossMode.Normal, true)]
    [InlineData(PowerLossMode.Aggressive, false)]
    [InlineData(PowerLossMode.Aggressive, true)]
    public void StopAtAnyOperation_KeepsTheIndex(PowerLossMode mode, bool loseStaging)
    {
        string root = Directory.CreateDirectory(Path.Combine(fixture.Path, $"{mode}-{loseStaging}")).FullName;
        string template = Path.Combine(root, "template");
        int generation = BuildOldIndex(template);

        int stopped = 0, resumed = 0;
        for (int operation = 1; ; operation++)
        {
            string parent = Directory.CreateDirectory(Path.Combine(root, $"{operation}")).FullName;
            string index = ChaosRoots.CopyFlat(template, Path.Combine(parent, "index"));
            string staging = Path.Combine(parent, "staging");
            var options = new IndexCodecMigrationOptions { DryRun = false, StagingDirectory = staging };
            var stop = new StorageStop(operation);
            var durability = new DurabilityOracle(index);
            durability.CaptureBaseline();
            bool succeeded = false;
            using (new StorageFaultPlan(parent) { Stop = stop })
            using (var plan = new StorageFaultPlan(index, byteBudget: null, durability) { Stop = stop })
            using (var directory = new MMapDirectory(index))
            {
                try { succeeded = IndexCodecMigrator.Migrate(directory, options).Succeeded; }
                catch (IOException) when (stop.Stopped) { }
                Assert.Null(plan.ObservationFailure);
            }

            durability.PowerLoss(mode);
            if (loseStaging && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);

            string label = $"{mode}, staging {(loseStaging ? "lost" : "kept")}, stopped at operation {operation}";
            int found = Generation(index);
            Assert.True(found == generation || found == generation + 1, $"{label}: generation {found}");
            // A migration that reported success must not be undone by losing power.
            if (succeeded)
                Assert.True(found == generation + 1, $"{label}: migration was lost");

            using (var directory = new MMapDirectory(index))
            {
                var second = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false });
                Assert.True(second.Succeeded, $"{label}: {string.Join("; ", second.Issues.Select(static issue => issue.Message))}");
                Assert.Empty(IndexCodecMigrator.Plan(directory).Actions);
            }
            AssertIndex(index, label);
            Assert.False(Directory.Exists(staging), $"{label}: staging files were left behind");
            Assert.Single(Directory.GetDirectories(parent));

            if (!stop.Stopped)
                break;
            stopped++;
            if (found == generation + 1)
                resumed++;
            Directory.Delete(parent, recursive: true);
        }

        Assert.True(stopped > 50, $"Only {stopped} operations.");
        Assert.InRange(resumed, 1, stopped - 1);
    }

    #region Helpers

    private static int BuildOldIndex(string path)
    {
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = true }))
        {
            for (int id = 0; id < Documents; id++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", $"{id}", stored: true));
                document.Add(new TextField("body", $"shared word{id}"));
                document.Add(new NumericField("price", id * 10));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        OldIndexFormat.RemoveFileRecords(path);
        OldIndexFormat.SetFormatVersion(Assert.Single(Directory.GetFiles(path, "*.nrm")), CodecConstants.NormsVersion - 1);
        File.Delete(Path.Combine(path, "write.lock"));
        return Generation(path);
    }

    private static int Generation(string path) => IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!.Generation;

    private static void AssertIndex(string path, string label)
    {
        using var directory = new MMapDirectory(path);
        var errors = IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).DetailedIssues
            .Where(static issue => issue.Severity == IndexCheckSeverity.Error).Select(static issue => issue.Message).ToList();
        Assert.True(errors.Count == 0, $"{label}: {string.Join("; ", errors)}");
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(Documents, searcher.Search(new TermQuery("body", "shared"), 10).TotalHits);
        for (int id = 0; id < Documents; id++)
        {
            var hit = Assert.Single(searcher.Search(new TermQuery("body", $"word{id}"), 10).ScoreDocs);
            Assert.Equal($"{id}", Assert.Single(searcher.GetStoredFields(hit.DocId)["id"]));
            Assert.Equal(hit.DocId, Assert.Single(searcher.Search(new RangeQuery("price", id * 10, id * 10), 10).ScoreDocs).DocId);
        }
    }

    #endregion
}
