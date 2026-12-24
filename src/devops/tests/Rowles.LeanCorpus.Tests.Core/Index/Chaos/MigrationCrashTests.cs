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
    [InlineData(null, Staging.Kept)]
    [InlineData(PowerLossMode.Normal, Staging.Damaged)]
    [InlineData(PowerLossMode.Aggressive, Staging.Kept)]
    [InlineData(PowerLossMode.Aggressive, Staging.Lost)]
    public void StopAtAnyOperation_KeepsTheIndex(PowerLossMode? powerLoss, Staging stagingAfter)
    {
        string root = Directory.CreateDirectory(Path.Combine(fixture.Path, $"{powerLoss}-{stagingAfter}")).FullName;
        string template = Path.Combine(root, "template");
        int generation = BuildOldIndex(template);

        int stopped = 0, resumed = 0;
        // File operations are far slower on Windows, so each case takes every fifth one there, from a different start.
        int step = OperatingSystem.IsWindows() ? 5 : 1;
        for (int operation = 1 + (int)stagingAfter % step; ; operation += step)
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

            if (powerLoss is { } mode)
                durability.PowerLoss(mode);
            if (stagingAfter == Staging.Lost && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
            string stagedNorms = Path.Combine(staging, "seg_0_migrated_1.nrm");
            if (stagingAfter == Staging.Damaged && File.Exists(stagedNorms))
            {
                // Just before the footer: only a checksum notices it.
                byte[] norms = File.ReadAllBytes(stagedNorms);
                norms[^(CodecFileWriter.FooterLength + 1)] ^= 1;
                File.WriteAllBytes(stagedNorms, norms);
            }

            string label = $"{powerLoss?.ToString() ?? "Process stopped"}, staging {stagingAfter}, stopped at operation {operation}";
            int found = Generation(index);
            Assert.True(found == generation || found == generation + 1, $"{label}: generation {found}");
            // A migration that reported success must not be undone by losing power.
            if (succeeded)
                Assert.True(found == generation + 1, $"{label}: migration was lost");

            using (var plan = new StorageFaultPlan(index, byteBudget: null, durability))
            using (var directory = new MMapDirectory(index))
            {
                var second = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false });
                Assert.True(second.Succeeded, $"{label}: {string.Join("; ", second.Issues.Select(static issue => issue.Message))}");
                Assert.Empty(IndexCodecMigrator.Plan(directory).Actions);
                Assert.Null(plan.ObservationFailure);
            }
            durability.PowerLoss(PowerLossMode.Aggressive);
            Assert.Equal(generation + 1, Generation(index));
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

        Assert.True(stopped * step > 50, $"Only {stopped} operations.");
        Assert.InRange(resumed, 1, stopped - 1);
    }

    [Fact(DisplayName = "Migration crash: Every published file is flushed and named before the commit that uses it")]
    public void Commit_IsPublishedAfterAllItsFilesAreDurable()
    {
        string index = Path.Combine(fixture.Path, "order", "index");
        int generation = BuildOldIndex(index);
        var log = new OperationLog();
        using (FileOperationInterception.Register(index, log))
        using (var directory = new MMapDirectory(index))
            Assert.True(IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false }).Succeeded);

        int commit = log.Entries.IndexOf((FileOperation.Move, $"segments_{generation + 1}"));
        int lastFile = log.Entries.FindLastIndex(entry => entry.Operation == FileOperation.Move && entry.Name.StartsWith("seg_0_migrated", StringComparison.Ordinal));
        Assert.InRange(lastFile, 0, commit - 1);
        Assert.Contains(log.Entries[lastFile..commit], static entry => entry.Operation == FileOperation.SyncDirectory);
    }

    [Fact(DisplayName = "Migration crash: A staged migration is reused only while its plan still fits")]
    public void StagedMigration_IsReusedOnlyForTheSamePlan()
    {
        // The same plan resumes from the staged files; any difference starts again.
        Assert.True(Resume("same", static action => action, out _));
        foreach (var (name, change) in new (string, Func<IndexCodecMigrationAction, IndexCodecMigrationAction>)[]
        {
            ("kind", static action => action with { Kind = IndexCodecMigrationActionKind.Reframe }),
            ("source", static action => action with { SourcePath = action.SourcePath + "x" }),
            ("target", static action => action with { TargetPath = action.TargetPath + "x" }),
            ("sources", static action => action with { SourcePaths = [.. action.SourcePaths, "x"] }),
            ("segment", static action => action with { SegmentId = action.SegmentId + "x" }),
            ("file", static action => action with { FileName = action.FileName + "x" }),
            ("format", static action => action with { FormatId = action.FormatId + "x" }),
            ("family", static action => action with { FamilyId = action.FamilyId + "x" }),
            ("compound", static action => action with { CompoundFileName = "x" }),
            ("from", static action => action with { FromVersion = (byte)(action.FromVersion!.Value - 1) }),
            ("to", static action => action with { ToVersion = (byte)(action.ToVersion!.Value + 1) }),
            ("executable", static action => action with { CanExecute = !action.CanExecute }),
            ("reason", static action => action with { ReasonCannotExecute = "x" }),
        })
            Assert.False(Resume(name, change, out _), $"Reused after a different {name}.");
    }

    [Fact(DisplayName = "Migration crash: A published commit that differs from the staged one is not trusted")]
    public void DifferentPublishedCommit_IsRefused()
    {
        string index = Interrupt("differs", FileOperation.SyncDirectory, afterPublication: true, out string staging);
        string staged = Path.Combine(staging, "segments_2");
        Assert.Equal(File.ReadAllBytes(staged), File.ReadAllBytes(Path.Combine(index, "segments_2")));
        File.AppendAllText(staged, " ");

        using var directory = new MMapDirectory(index);
        Assert.Contains("differs", Assert.Throws<InvalidDataException>(() =>
            IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false })).Message, StringComparison.Ordinal);
        Assert.True(File.Exists(staged));
        Assert.True(File.Exists(Path.Combine(index, "segments_1")));
    }

    #region Helpers

    public enum Staging { Kept, Damaged, Lost }

    /// <summary>Fails a migration at its commit, changes the recorded plan and migrates again.</summary>
    private bool Resume(string name, Func<IndexCodecMigrationAction, IndexCodecMigrationAction> change, out string index)
    {
        index = Interrupt(name, FileOperation.Move, afterPublication: false, out string staging);
        var marker = IndexMigrationRecovery.GetState(index);
        Assert.Equal(IndexMigrationState.Failed, marker.State);
        IndexMigrationRecovery.WriteMarker(index, marker with { PlannedActions = [.. marker.PlannedActions.Select(change)] }, durable: false);

        using var directory = new MMapDirectory(index);
        var result = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false });
        Assert.True(result.Succeeded, string.Join("; ", result.Issues.Select(static issue => issue.Message)));
        AssertIndex(index, name);
        Assert.False(Directory.Exists(staging));
        return result.StagingDirectory == staging;
    }

    private string Interrupt(string name, FileOperation operation, bool afterPublication, out string staging)
    {
        string index = Path.Combine(fixture.Path, name, "index");
        BuildOldIndex(index);
        var faults = new OperationLog
        {
            // The commit's rename, or the directory flush that follows it.
            Fail = (candidate, path) => candidate == operation &&
                (afterPublication ? File.Exists(Path.Combine(index, "segments_2")) : Path.GetFileName(path) == "segments_2")
        };
        using var directory = new MMapDirectory(index);
        using (FileOperationInterception.Register(index, faults))
        {
            try { Assert.False(IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false }).Succeeded); }
            catch (IOException) when (afterPublication) { }
        }
        staging = IndexMigrationRecovery.GetState(index).StagingDirectory;
        Assert.True(Directory.Exists(staging));
        return index;
    }

    private sealed class OperationLog : IFileOperationObserver
    {
        internal List<(FileOperation Operation, string Name)> Entries { get; } = [];
        internal Func<FileOperation, string, bool>? Fail { get; init; }

        public void Before(FileOperation operation, string path)
        {
            if (Fail?.Invoke(operation, path) == true)
                throw new IOException("Injected failure.");
        }

        public void Completed(FileOperation operation, string path, string? source = null) => Entries.Add((operation, Path.GetFileName(path)));
        public void ReportFailure(Exception exception) => throw exception;
        public IEnumerable<string> Enumerate(string path, IEnumerable<string> entries) => entries;
        public Stream Wrap(string path, FileStream stream) => stream;
    }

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
