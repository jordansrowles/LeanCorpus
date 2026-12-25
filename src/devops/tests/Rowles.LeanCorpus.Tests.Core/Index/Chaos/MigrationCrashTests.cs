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

    #region Staging directories of somebody else

    [Theory(DisplayName = "Migration staging: An existing directory is refused, however often the migration is tried")]
    [InlineData(true)]
    [InlineData(false)]
    public void ExistingDirectory_IsRefusedAndLeftAlone(bool occupied)
    {
        string index = Path.Combine(fixture.Path, $"occupied-{occupied}", "index");
        BuildOldIndex(index);
        string staging = Path.Combine(fixture.Path, $"occupied-{occupied}", "mine");
        string? mine = Occupy(staging, occupied);
        string[] before = [.. Directory.GetFiles(index).Order(StringComparer.Ordinal)];

        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var directory = new MMapDirectory(index);
            var refused = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false, StagingDirectory = staging });
            Assert.False(refused.Succeeded);
            Assert.Contains(refused.Issues, static issue => issue.Message.Contains("already exists", StringComparison.Ordinal));
            // Nothing was started, so nothing stops the index from being used or migrated another way.
            Assert.Equal(IndexMigrationState.None, IndexMigrationRecovery.GetState(index).State);
            Assert.Equal(before, Directory.GetFiles(index).Order(StringComparer.Ordinal));
            AssertKept(staging, mine);
        }

        Migrate(index);
        AssertKept(staging, mine);
    }

    [Theory(DisplayName = "Migration staging: A path used again after a migration belongs to its new owner")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void PathUsedAgainAfterAMigration_IsLeftAlone(bool occupied, bool olderFiles)
    {
        string index = Path.Combine(fixture.Path, $"again-{occupied}-{olderFiles}", "index");
        BuildOldIndex(index);
        string staging = Path.Combine(fixture.Path, $"again-{occupied}-{olderFiles}", "staging");
        Migrate(index, staging);
        Assert.False(Directory.Exists(staging));
        string? mine = Occupy(staging, occupied);

        if (olderFiles)
        {
            OldIndexFormat.RemoveFileRecords(index);
            string segment = Assert.Single(IndexRecovery.RecoverLatestCommit(index, cleanupOrphans: false)!.SegmentIds);
            OldIndexFormat.SetFormatVersion(Path.Combine(index, segment + ".nrm"), CodecConstants.NormsVersion - 1);
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            Migrate(index);
            AssertKept(staging, mine);
        }
    }

    [Theory(DisplayName = "Migration staging: A path taken over during an interrupted migration belongs to its new owner")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void PathTakenOverAfterAnInterruption_IsLeftAlone(bool published, bool rollBack)
    {
        string index = Interrupt($"taken-{published}-{rollBack}", published ? FileOperation.SyncDirectory : FileOperation.Move, published, out string staging);
        Directory.Delete(staging, recursive: true);
        string? mine = Occupy(staging, occupied: true);
        if (rollBack)
        {
            IndexMigrationRecovery.WriteMarker(index, IndexMigrationRecovery.GetState(index) with { State = IndexMigrationState.InProgress }, durable: false);
            IndexMigrationRecovery.RollBack(index);
            Assert.Equal(IndexMigrationState.None, IndexMigrationRecovery.GetState(index).State);
            AssertKept(staging, mine);
        }

        Migrate(index);
        AssertKept(staging, mine);
    }

    [Theory(DisplayName = "Migration staging: A staged migration in a directory of another owner is neither used nor removed")]
    [InlineData(false)]
    [InlineData(true)]
    public void StagedMigrationOfAnotherOwner_IsLeftAlone(bool olderVersion)
    {
        string index = Interrupt($"unowned-{olderVersion}", FileOperation.Move, afterPublication: false, out string staging);
        // A complete staged migration, but in a directory that no longer has the mark of the one that wrote the marker.
        File.Delete(Assert.Single(Directory.GetFiles(staging, "migration_owner_*")));
        string mine = Occupy(staging, occupied: true)!;
        if (olderVersion)
        {
            // Older versions left no mark, and a directory whose name the caller chose may be anybody's.
            string chosen = Path.Combine(Path.GetDirectoryName(staging)!, "chosen");
            Directory.Move(staging, chosen);
            mine = Path.Combine(chosen, Path.GetRelativePath(staging, mine));
            staging = chosen;
            IndexMigrationRecovery.WriteMarker(index, IndexMigrationRecovery.GetState(index) with { StagingDirectory = staging, StagingOwner = null }, durable: false);
        }
        string[] before = [.. Directory.GetFileSystemEntries(staging).Order(StringComparer.Ordinal)];

        Assert.NotEqual(staging, Migrate(index).StagingDirectory);

        Assert.Equal(before, Directory.GetFileSystemEntries(staging).Order(StringComparer.Ordinal));
        Assert.Equal("mine", File.ReadAllText(mine));
    }

    [Fact(DisplayName = "Migration staging: From an older version, only a directory with a generated name is removed")]
    public void UnclaimedDirectory_IsRemovedOnlyWithAGeneratedName()
    {
        string index = Interrupt("older", FileOperation.Move, afterPublication: false, out string generated);
        foreach (string owner in Directory.GetFiles(generated, "migration_owner_*"))
            File.Delete(owner);
        File.WriteAllText(Path.Combine(generated, "segments_2"), "damaged");
        string chosen = Path.Combine(fixture.Path, "older", "chosen");
        foreach (var (staging, removed) in new[] { (chosen, false), (generated, true), (generated + "0", false), (Path.Combine(fixture.Path, "older", $"other.migration-{Guid.NewGuid():N}"), false) })
        {
            if (staging != generated)
                Occupy(staging, occupied: true);
            IndexMigrationRecovery.WriteMarker(index, IndexMigrationRecovery.GetState(index) with
            {
                State = IndexMigrationState.InProgress,
                SourceDirectory = index,
                StagingDirectory = staging,
                StagingOwner = null,
                SourceCommitGeneration = 1,
            }, durable: false);
            IndexMigrationRecovery.RollBack(index);
            Assert.Equal(!removed, Directory.Exists(staging));
        }

        Migrate(index);
    }

    [Fact(DisplayName = "Migration staging: A resumed migration owns its directory too")]
    public void ResumedMigration_OwnsItsDirectory()
    {
        string index = Interrupt("resumed-twice", FileOperation.Move, afterPublication: false, out string staging);
        Assert.Equal(staging, FailAtCommit(index));
        // Too damaged to resume from again, so it has to be removed.
        File.WriteAllText(Path.Combine(staging, "segments_2"), "damaged");
        Assert.NotEqual(staging, Migrate(index).StagingDirectory);
        Assert.False(Directory.Exists(staging));
    }

    [Fact(DisplayName = "Migration staging: Rolling back never removes the index itself")]
    public void RollBack_KeepsTheIndex()
    {
        // As if somebody had opened a leftover staging directory as the index.
        string source = Path.Combine(fixture.Path, "itself", "index"), index = $"{source}.migration-{Guid.NewGuid():N}";
        BuildOldIndex(index);
        var now = DateTimeOffset.UtcNow;
        IndexMigrationRecovery.WriteMarker(index, new IndexMigrationMarker
        {
            State = IndexMigrationState.InProgress,
            SourceDirectory = source,
            StagingDirectory = index,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            PlannedActions = [],
        }, durable: false);
        IndexMigrationRecovery.RollBack(index);
        Migrate(index);
    }

    [Fact(DisplayName = "Migration staging: A migration interrupted by an older version is still resumed")]
    public void UnclaimedStagedMigration_IsResumed()
    {
        string index = Interrupt("older-resumed", FileOperation.Move, afterPublication: false, out string staging);
        File.Delete(Assert.Single(Directory.GetFiles(staging, "migration_owner_*")));
        IndexMigrationRecovery.WriteMarker(index, IndexMigrationRecovery.GetState(index) with { StagingOwner = null }, durable: false);

        Assert.Equal(staging, Migrate(index).StagingDirectory);
        Assert.False(Directory.Exists(staging));
    }

    private static IndexCodecMigrationResult Migrate(string index, string? staging = null)
    {
        using var directory = new MMapDirectory(index);
        var result = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false, StagingDirectory = staging });
        Assert.True(result.Succeeded, string.Join("; ", result.Issues.Select(static issue => issue.Message)));
        AssertIndex(index, "migrated");
        return result;
    }

    /// <summary>Makes a directory that no migration created, and returns the file in it if there is one.</summary>
    private static string? Occupy(string path, bool occupied)
    {
        string inner = Directory.CreateDirectory(Path.Combine(path, occupied ? "inner" : "")).FullName;
        if (!occupied)
            return null;
        string file = Path.Combine(inner, "mine.txt");
        File.WriteAllText(file, "mine");
        return file;
    }

    private static void AssertKept(string directory, string? file)
    {
        Assert.True(Directory.Exists(directory), "The directory was removed.");
        Assert.Equal(file is null ? 0 : 1, Directory.GetFileSystemEntries(directory).Length);
        if (file is not null)
            Assert.Equal("mine", File.ReadAllText(file));
    }

    #endregion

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
        staging = FailAt(index, operation, afterPublication);
        return index;
    }

    private static string FailAtCommit(string index) => FailAt(index, FileOperation.Move, afterPublication: false);

    /// <summary>Starts a migration that fails, and returns the staging directory it leaves.</summary>
    private static string FailAt(string index, FileOperation operation, bool afterPublication)
    {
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
        string staging = IndexMigrationRecovery.GetState(index).StagingDirectory;
        Assert.True(Directory.Exists(staging));
        return staging;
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
        Assert.Empty(Directory.GetFiles(path, "migration_owner_*"));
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
