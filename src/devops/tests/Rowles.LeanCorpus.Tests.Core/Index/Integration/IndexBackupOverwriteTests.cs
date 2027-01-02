using System.Text.Json.Nodes;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Shared.Concurrency;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>A backup that is being replaced stays usable until the new one is complete, wherever the work stops.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class IndexBackupOverwriteTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.CreateDirectoryPath("chaos", "backup_overwrite_");

    public void Dispose() => RepositoryTemporaryStorage.DeleteDirectory(_root);

    #region Overwrite

    [Fact(DisplayName = "Backup overwrite: The new backup takes the place of everything in the folder")]
    public void Overwrite_ReplacesTheWholeFolder()
    {
        var (index, previous) = CreateIndexAndBackup();
        Directory.CreateDirectory(Path.Combine(previous, "folder", "inner"));
        File.WriteAllText(Path.Combine(previous, "folder", "inner", "note.txt"), "note");
        File.WriteAllText(Path.Combine(previous, "note.txt"), "note");
        AddDocument(index, 2);

        var result = IndexBackup.Backup(index, previous, Overwrite, TestContext.Current.CancellationToken);

        Assert.Equal(previous, result.BackupDirectoryPath);
        Assert.Equal(2, CountRestored("replaced", previous));
        Assert.Equal(
            result.CopiedFiles.Append(IndexBackup.ManifestFileName).Order(StringComparer.Ordinal),
            Directory.GetFileSystemEntries(previous).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory(DisplayName = "Backup overwrite: A failure at any point keeps the previous backup")]
    [InlineData(FileOperation.Open)]
    [InlineData(FileOperation.Write)]
    [InlineData(FileOperation.Flush)]
    [InlineData(FileOperation.SyncDirectory)]
    [InlineData(FileOperation.Move)]
    [InlineData(FileOperation.MoveDirectory)]
    [InlineData(FileOperation.Enumerate)]
    [InlineData(FileOperation.DeleteDirectory)]
    public void Overwrite_FailureAtAnyPoint_KeepsThePreviousBackup(object operation)
    {
        var (index, previous) = CreateIndexAndBackup();
        Directory.CreateDirectory(Path.Combine(previous, "folder"));
        AddDocument(index, 2);
        string[] before = ReadFolder(previous);
        int failures = 0;

        for (int occurrence = 1; ; occurrence++)
        {
            string target = Copy(previous, $"target_{occurrence}");
            Exception? error;
            bool reached;
            using (var plan = new StorageFaultPlan(target, new StorageRule((FileOperation)operation, StorageEffect.Fail, "", occurrence)))
            {
                error = Record.Exception(() => IndexBackup.Backup(index, target, Overwrite, TestContext.Current.CancellationToken));
                reached = plan.HitCount(0) >= occurrence;
            }

            if (error is not null)
            {
                failures++;
                Assert.IsAssignableFrom<IOException>(error);
                Assert.Equal(before, ReadFolder(target));
                Assert.Empty(Directory.GetDirectories(target, "*.tmp"));
            }

            Assert.Equal(error is null ? 2 : 1, CountRestored($"restored_{occurrence}", target));
            Directory.Delete(target, recursive: true);
            if (!reached)
                break;
        }

        // Only clearing up afterwards may fail without failing the backup.
        Assert.Equal((FileOperation)operation == FileOperation.DeleteDirectory, failures == 0);
    }

    [Fact(DisplayName = "Backup overwrite: Stopping at any point never loses a file or leaves a mixture that passes as a backup")]
    public void Overwrite_StoppedAtAnyPoint_LosesNothing()
    {
        var (index, previous) = CreateIndexAndBackup();
        AddDocument(index, 2);
        var before = ReadFolder(previous).Select(FileAndContent).ToArray();
        int withoutManifest = 0;

        for (int operation = 1; ; operation++)
        {
            string target = Copy(previous, $"target_{operation}");
            var stop = new StorageStop(operation);
            using (new StorageFaultPlan(target) { Stop = stop })
                Record.Exception(() => IndexBackup.Backup(index, target, Overwrite, TestContext.Current.CancellationToken));

            if (File.Exists(Path.Combine(target, IndexBackup.ManifestFileName)))
            {
                Assert.InRange(CountRestored($"restored_{operation}", target), 1, 2);
            }
            else
            {
                withoutManifest++;
                Assert.Subset(ReadFolder(target).Select(FileAndContent).ToHashSet(), before.ToHashSet());
                Assert.Throws<InvalidDataException>(() => IndexBackup.ValidateBackup(target));
            }

            // The next backup clears up whatever the stopped one left.
            IndexBackup.Backup(index, target, Overwrite, TestContext.Current.CancellationToken);
            Assert.Equal(2, CountRestored($"again_{operation}", target));
            Assert.Empty(Directory.GetDirectories(target));
            Directory.Delete(target, recursive: true);
            if (!stop.Stopped)
                break;
        }

        Assert.NotEqual(0, withoutManifest);
    }

    [Fact(DisplayName = "Backup overwrite: The swap is made durable, and so is putting the previous backup back")]
    public void Overwrite_SwapAndRollback_AreDurable()
    {
        var (index, previous) = CreateIndexAndBackup();
        AddDocument(index, 2);
        string[] before = ReadFolder(previous);
        using var plan = new StorageFaultPlan(previous, new StorageRule(FileOperation.SyncDirectory, StorageEffect.Fail, Path.GetFileName(previous)));

        Assert.Throws<DiskSyncException>(() => IndexBackup.Backup(index, previous, Overwrite, TestContext.Current.CancellationToken));

        Assert.Equal(2, plan.HitCount(0));
        Assert.Equal(before, ReadFolder(previous));
    }

    [Fact(DisplayName = "Backup overwrite: If the previous backup cannot be put back, the error says where both copies are")]
    public void Overwrite_RollbackFails_NamesBothCopies()
    {
        var (index, previous) = CreateIndexAndBackup();
        AddDocument(index, 2);
        int copied = IndexBackup.CreateManifest(index).Files.Count + 1;

        IOException error;
        using (new StorageFaultPlan(previous,
            new StorageRule(FileOperation.Move, StorageEffect.Fail, "", copied + 3),
            new StorageRule(FileOperation.Move, StorageEffect.Fail, "", copied + 4)))
            error = Assert.Throws<IOException>(() => IndexBackup.Backup(index, previous, Overwrite, TestContext.Current.CancellationToken));

        Assert.Equal(2, Assert.IsType<AggregateException>(error.InnerException).InnerExceptions.Count);
        Assert.All(Directory.GetDirectories(previous), directory => Assert.Contains(directory, error.Message, StringComparison.Ordinal));
        Assert.Equal(2, Directory.GetDirectories(previous).Length);
    }

    [Fact(DisplayName = "Backup overwrite: A cancelled backup keeps the previous one")]
    public async Task Overwrite_Cancelled_KeepsThePreviousBackup()
    {
        var (index, previous) = CreateIndexAndBackup();
        AddDocument(index, 2);
        string[] before = ReadFolder(previous);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var plan = new StorageFaultPlan(previous, new StorageRule(FileOperation.Move, StorageEffect.Block, IndexBackup.ManifestFileName));

        await CancelWhilePausedAsync(plan, FileOperation.Move, cancellation,
            () => IndexBackup.Backup(index, previous, Overwrite, cancellation.Token));

        Assert.Equal(before, ReadFolder(previous));
        Assert.Empty(Directory.GetDirectories(previous));
    }

    [Fact(DisplayName = "Restore: Cancelling while the restored copy is checked keeps the target")]
    public async Task Restore_CancelledDuringCheck_KeepsTheTarget()
    {
        var (index, backup) = CreateIndexAndBackup();
        AddDocument(index, 2);
        string targets = Path.Combine(_root, "targets");
        Directory.CreateDirectory(targets);
        string target = Copy(index, Path.Combine("targets", "target"));
        string[] before = ReadFolder(target);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var plan = new StorageFaultPlan(targets, new StorageRule(FileOperation.Open, StorageEffect.Block, ".seg"));

        await CancelWhilePausedAsync(plan, FileOperation.Open, cancellation,
            () => IndexBackup.Restore(backup, target, new IndexRestoreOptions { OverwriteTargetDirectory = true }, cancellation.Token));

        Assert.Equal(before, ReadFolder(target));
        Assert.Equal([target], Directory.GetDirectories(targets));
    }

    #endregion

    #region Chains

    [Fact(DisplayName = "Backup chain: Each backup in a chain restores the documents of its own time")]
    public void Chain_EachLinkRestoresItsOwnDocuments()
    {
        var chain = CreateChain(out _, length: 5);

        for (int length = 1; length <= chain.Length; length++)
        {
            Assert.Equal(length, IndexBackup.ValidateBackup(chain[..length]).ChainDepth);
            IndexBackup.Restore(chain[..length], Path.Combine(_root, $"link_{length}"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(length, CountDocuments(Path.Combine(_root, $"link_{length}")));
        }
    }

    [Theory(DisplayName = "Backup chain: An incremental backup does not overwrite one it depends on")]
    [InlineData(2, 0)]
    [InlineData(3, 0)]
    [InlineData(3, 1)]
    [InlineData(4, 0)]
    [InlineData(4, 2)]
    public void Incremental_OverAnEarlierLink_IsRefused(int length, int overwritten)
    {
        var chain = CreateChain(out string index, length);
        string[][] before = [.. chain.Select(ReadFolder)];

        var error = Assert.Throws<InvalidOperationException>(() => IndexBackup.Backup(index, chain[overwritten], new IndexBackupOptions
        {
            OverwriteBackupDirectory = true,
            PreviousBackupDirectoryPath = chain[^1],
        }, TestContext.Current.CancellationToken));

        Assert.Contains(chain[overwritten], error.Message, StringComparison.Ordinal);
        Assert.Equal(before, chain.Select(ReadFolder));
        Assert.Equal(length, IndexBackup.ValidateBackup(chain).ChainDepth);
    }

    [Theory(DisplayName = "Backup chain: An incremental backup does not overwrite a folder that holds one it depends on")]
    [InlineData("full")]
    [InlineData("older/full")]
    public void Incremental_OverAFolderHoldingAnEarlierLink_IsRefused(string inside)
    {
        string index = Path.Combine(_root, "index"), week = Path.Combine(_root, "week");
        string[] chain = [Path.Combine(week, inside), Path.Combine(_root, "monday")];
        Directory.CreateDirectory(week);
        File.WriteAllText(Path.Combine(week, "notes.txt"), "mine");
        for (int i = 0; i < chain.Length; i++)
        {
            AddDocument(index, i + 1);
            IndexBackup.Backup(index, chain[i], new IndexBackupOptions { PreviousBackupDirectoryPath = i == 0 ? null : chain[0] }, TestContext.Current.CancellationToken);
        }
        string[] before = ReadFolder(week);

        var error = Assert.Throws<InvalidOperationException>(() => IndexBackup.Backup(index, week, new IndexBackupOptions
        {
            OverwriteBackupDirectory = true,
            PreviousBackupDirectoryPath = chain[1],
        }, TestContext.Current.CancellationToken));

        Assert.Contains(Path.GetFullPath(chain[0]), error.Message, StringComparison.Ordinal);
        Assert.Equal(before, ReadFolder(week));
        IndexBackup.Restore(chain, Path.Combine(_root, "restored"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, CountDocuments(Path.Combine(_root, "restored")));
    }

    [Fact(DisplayName = "Backup chain: A weekly rotation can reuse the folders of the week before")]
    public void Incremental_WeeklyRotation_ReusesFolders()
    {
        string[] chain = CreateChain(out string index, length: 4);
        for (int day = 0; day < chain.Length; day++)
        {
            AddDocument(index, 5 + day);
            IndexBackup.Backup(index, chain[day], new IndexBackupOptions
            {
                OverwriteBackupDirectory = true,
                PreviousBackupDirectoryPath = day == 0 ? null : chain[day - 1],
            }, TestContext.Current.CancellationToken);
        }

        IndexBackup.Restore(chain, Path.Combine(_root, "week"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(8, CountDocuments(Path.Combine(_root, "week")));
    }

    [Theory(DisplayName = "Backup chain: An incremental backup can overwrite a folder that is no part of its chain")]
    [InlineData("other full backup")]
    [InlineData("sibling of the parent")]
    [InlineData("no manifest")]
    [InlineData("damaged manifest")]
    [InlineData("unknown version")]
    public void Incremental_OverAnUnrelatedFolder_IsAllowed(string contents)
    {
        string[] chain = CreateChain(out string index, length: 2);
        string target = Path.Combine(_root, "unrelated");
        string manifest = Path.Combine(target, IndexBackup.ManifestFileName);
        IndexBackup.Backup(index, target, new IndexBackupOptions
        {
            PreviousBackupDirectoryPath = contents == "sibling of the parent" ? chain[0] : null,
        }, TestContext.Current.CancellationToken);
        switch (contents)
        {
            case "no manifest": File.Delete(manifest); break;
            case "damaged manifest": File.WriteAllText(manifest, "{"); break;
            case "unknown version": File.WriteAllText(manifest, """{"FormatVersion":"99"}"""); break;
        }

        AddDocument(index, 3);
        IndexBackup.Backup(index, target, new IndexBackupOptions
        {
            OverwriteBackupDirectory = true,
            PreviousBackupDirectoryPath = chain[^1],
        }, TestContext.Current.CancellationToken);

        IndexBackup.Restore([.. chain, target], Path.Combine(_root, "unrelated_restored"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, CountDocuments(Path.Combine(_root, "unrelated_restored")));
    }

    [Fact(DisplayName = "Backup chain: A parent manifest is read once, so its contents and checksum agree")]
    public void ParentManifest_IsReadOnce()
    {
        string[] chain = CreateChain(out string index, length: 2);
        string next = Path.Combine(_root, "next");
        using var plan = new StorageFaultPlan(chain[1], new StorageRule(FileOperation.Open, StorageEffect.Fail, IndexBackup.ManifestFileName, Occurrence: 2));

        IndexBackup.Backup(index, next, new IndexBackupOptions { PreviousBackupDirectoryPath = chain[1] }, TestContext.Current.CancellationToken);

        Assert.Equal(1, plan.HitCount(0));
    }

    [Fact(DisplayName = "Backup chain: Restoring reads each manifest once, so its contents and checksum agree")]
    public void ChainManifests_AreReadOnce()
    {
        string[] chain = CreateChain(out _, length: 2);
        using var plan = new StorageFaultPlan(chain[0], new StorageRule(FileOperation.Open, StorageEffect.Fail, IndexBackup.ManifestFileName, Occurrence: 2));

        IndexBackup.Restore(chain, Path.Combine(_root, "read_once"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, plan.HitCount(0));
    }

    [Fact(DisplayName = "Backup manifest: A manifest saved with a byte order mark can still be read")]
    public void Manifest_WithByteOrderMark_IsRead()
    {
        var (_, backup) = CreateIndexAndBackup();
        string path = Path.Combine(backup, IndexBackup.ManifestFileName);
        File.WriteAllText(path, File.ReadAllText(path), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        Assert.Equal(1, IndexBackup.ReadManifest(backup).CommitGeneration);
        Assert.Equal(1, CountRestored("with_mark", backup));
    }

    [Theory(DisplayName = "Backup manifest: Both ways of checking a backup refuse the same faults")]
    [InlineData("no files", "does not list its commit file")]
    [InlineData("no commit", "does not list its commit file")]
    [InlineData("listed twice", "more than once")]
    [InlineData("not present", "does not contain")]
    public void Validate_BothOverloads_RefuseTheSameFaults(string fault, string message)
    {
        var (_, backup) = CreateIndexAndBackup();
        string path = Path.Combine(backup, IndexBackup.ManifestFileName);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        var files = manifest["Files"]!.AsArray();
        var commit = files.First(static file => (bool)file!["IsCommitFile"]!)!;
        switch (fault)
        {
            case "no files": files.Clear(); break;
            case "no commit": files.Remove(commit); break;
            case "listed twice": files.Add(files[0]!.DeepClone()); break;
            default: files[0]!["PresentInBackup"] = false; break;
        }
        File.WriteAllText(path, manifest.ToJsonString());

        Assert.Contains(message, Assert.Throws<InvalidDataException>(() => IndexBackup.ValidateBackup(backup)).Message, StringComparison.Ordinal);
        Assert.Contains(message, Assert.Throws<InvalidDataException>(() => IndexBackup.ValidateBackup([backup])).Message, StringComparison.Ordinal);
    }

    #endregion

    #region Helpers

    private static IndexBackupOptions Overwrite => new() { OverwriteBackupDirectory = true };

    private static async Task CancelWhilePausedAsync(StorageFaultPlan plan, FileOperation operation, CancellationTokenSource cancellation, Action work)
    {
        await using var schedule = new DeterministicSchedule<FileOperation>(plan, TimeSpan.FromSeconds(30));
        plan.Schedule = schedule;
        schedule.Pause(new(operation));
        var running = Task.Run(work, TestContext.Current.CancellationToken);
        await schedule.WaitAsync(new(operation), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        schedule.Resume(new(operation));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    private (string Index, string Backup) CreateIndexAndBackup()
    {
        string index = Path.Combine(_root, "index"), backup = Path.Combine(_root, "backup");
        AddDocument(index, 1);
        IndexBackup.Backup(index, backup, cancellationToken: TestContext.Current.CancellationToken);
        return (index, backup);
    }

    private string[] CreateChain(out string index, int length)
    {
        index = Path.Combine(_root, "chain_index");
        string[] chain = [.. Enumerable.Range(1, length).Select(link => Path.Combine(_root, $"chain_{link}"))];
        for (int i = 0; i < length; i++)
        {
            AddDocument(index, i + 1);
            IndexBackup.Backup(index, chain[i], new IndexBackupOptions { PreviousBackupDirectoryPath = i == 0 ? null : chain[i - 1] }, TestContext.Current.CancellationToken);
        }
        return chain;
    }

    private static void AddDocument(string index, int id)
    {
        Directory.CreateDirectory(index);
        using var directory = new MMapDirectory(index);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance, UseCompoundFile = false });
        var document = new LeanDocument();
        document.Add(new StringField("id", $"{id}"));
        document.Add(new TextField("body", "shared"));
        writer.AddDocument(document);
        writer.Commit();
    }

    private int CountRestored(string name, string backup)
    {
        string path = Path.Combine(_root, name);
        IndexBackup.ValidateBackup(backup);
        IndexBackup.Restore(backup, path, cancellationToken: TestContext.Current.CancellationToken);
        int count = CountDocuments(path);
        Directory.Delete(path, recursive: true);
        return count;
    }

    private static int CountDocuments(string path)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        return searcher.Search(new TermQuery("body", "shared"), 100, TestContext.Current.CancellationToken).TotalHits;
    }

    private string Copy(string source, string name)
    {
        string target = Path.Combine(_root, name);
        Directory.CreateDirectory(target);
        foreach (string directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
        return target;
    }

    private static string[] ReadFolder(string path)
        => [.. Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => $"{Path.GetRelativePath(path, file)} {Convert.ToHexString(File.ReadAllBytes(file))}")];

    private static string FileAndContent(string entry) => Path.GetFileName(entry);

    #endregion
}
