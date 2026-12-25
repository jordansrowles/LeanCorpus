using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Fixtures;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Indexing;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Store.Chaos;

/// <summary>Contracts of the funnel registration and the durability oracle themselves.</summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Store)]
[Collection(FileSystemCounterCollection.Name)]
public sealed class StorageFaultContractTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    private string Root()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    #region Durability oracle

    public static TheoryData<string, bool, bool, PowerLossMode> OracleCases()
    {
        var data = new TheoryData<string, bool, bool, PowerLossMode>();
        foreach (string change in new[] { "fresh", "overwritten", "renamed", "deleted" })
        foreach (bool fileSync in new[] { false, true })
        foreach (bool barrier in new[] { false, true })
        foreach (var mode in new[] { PowerLossMode.Normal, PowerLossMode.Aggressive })
        {
            if (change != "deleted" || !fileSync)
                data.Add(change, fileSync, barrier, mode);
        }
        return data;
    }

    /// <summary>
    /// Each namespace change against a durable baseline file, with and without a file sync and a
    /// directory barrier. The expectations are written from the model, not read back from the oracle.
    /// </summary>
    [Theory]
    [MemberData(nameof(OracleCases))]
    public void OracleSeparatesDataFromNamespaceBarriers(string change, bool fileSync, bool barrier, PowerLossMode mode)
    {
        string root = Root();
        string old = Path.Combine(root, "old");
        string moved = Path.Combine(root, "moved");
        string fresh = Path.Combine(root, "fresh");
        File.WriteAllBytes(old, [9]);
        var oracle = new DurabilityOracle(root);
        oracle.CaptureBaseline();
        using var plan = new StorageFaultPlan(root, byteBudget: null, durability: oracle);
        using var platform = PlatformFileSystem.OverrideForTesting(new CountingPlatform());

        string? written = change switch { "fresh" => fresh, "overwritten" => old, _ => null };
        if (written is not null)
        {
            using var output = FileOpenRetry.Open(written, FileMode.Create, FileAccess.Write, FileShare.None);
            output.Write([1, 2]);
        }
        if (change == "renamed")
            FileOpenRetry.Move(old, moved);
        if (change == "deleted")
            FileOpenRetry.Delete(old);
        if (fileSync)
            PlatformFileSystem.SyncFile(change == "renamed" ? moved : written!);
        if (barrier)
            Assert.Equal(DirectorySyncResult.Succeeded, PlatformFileSystem.SyncDirectory(root));
        Assert.Null(plan.ObservationFailure);
        oracle.PowerLoss(mode);

        bool keepsNamespace = mode == PowerLossMode.Normal || barrier;
        byte[] newData = fileSync ? [1, 2] : [];
        switch (change)
        {
            case "fresh":
                // A new name survives only with a barrier; its data only with a sync.
                Assert.Equal(keepsNamespace, File.Exists(fresh));
                if (keepsNamespace)
                    Assert.Equal(newData, File.ReadAllBytes(fresh));
                Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(old));
                break;
            case "overwritten":
                // An existing name never disappears; unsynced bytes fall back to the durable ones.
                Assert.Equal(fileSync ? new byte[] { 1, 2 } : [9], File.ReadAllBytes(old));
                break;
            case "renamed":
                // The durable bytes follow whichever name the namespace keeps.
                Assert.Equal(keepsNamespace, File.Exists(moved));
                Assert.Equal(!keepsNamespace, File.Exists(old));
                Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(keepsNamespace ? moved : old));
                break;
            case "deleted":
                Assert.Equal(!keepsNamespace, File.Exists(old));
                if (!keepsNamespace)
                    Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(old));
                break;
        }
    }

    [Fact]
    public void JournalReplaysTheSameReconciliationInAnotherProcess()
    {
        string root = Root();
        string journal = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N") + ".journal");
        File.WriteAllBytes(Path.Combine(root, "old"), [9]);
        var oracle = new DurabilityOracle(root, journal);
        oracle.CaptureBaseline();
        using (var plan = new StorageFaultPlan(root, byteBudget: null, durability: oracle))
        using (PlatformFileSystem.OverrideForTesting(new CountingPlatform()))
        {
            using (var output = FileOpenRetry.Open(Path.Combine(root, "new"), FileMode.Create, FileAccess.Write, FileShare.None))
                output.Write([1, 2]);
            PlatformFileSystem.SyncFile(Path.Combine(root, "new"));
            PlatformFileSystem.SyncDirectory(root);
            FileOpenRetry.Move(Path.Combine(root, "new"), Path.Combine(root, "renamed"));
            FileOpenRetry.Delete(Path.Combine(root, "old"));
        }

        var loaded = DurabilityOracle.Load(root, journal);
        foreach (var mode in new[] { PowerLossMode.Normal, PowerLossMode.Aggressive })
        {
            string live = ChaosRoots.CopyFlat(root, Path.Combine(fixture.Path, Guid.NewGuid().ToString("N")));
            string replayed = ChaosRoots.CopyFlat(root, Path.Combine(fixture.Path, Guid.NewGuid().ToString("N")));
            oracle.Reconcile(mode, live);
            loaded.Reconcile(mode, replayed);
            // The file was synced under its first name, and the rename and delete were not.
            string[] expected = mode == PowerLossMode.Normal ? ["renamed=0102"] : ["new=0102", "old=09"];
            Assert.Equal(expected, Snapshot(live));
            Assert.Equal(expected, Snapshot(replayed));
        }
        Assert.Throws<ArgumentException>(() => new DurabilityOracle(root, Path.Combine(root, "journal")));
        File.AppendAllText(journal, "unknown\tname\t\t\n");
        Assert.Throws<InvalidDataException>(() => DurabilityOracle.Load(root, journal));
    }

    #endregion

    #region Registration

    [Fact]
    public void ObserverCompletionFailureIsReportedAndNeverRetried()
    {
        string root = Root();
        string source = Path.Combine(root, "source");
        string destination = Path.Combine(root, "destination");
        File.WriteAllBytes(source, [1]);
        var observer = new ThrowingObserver();
        using (FileOperationInterception.Register(root, observer))
        {
            FileOpenRetry.Move(source, destination);
            FileOpenRetry.Delete(destination);
        }
        // The rename completed once and the failure surfaced through the observer, not as a retry.
        Assert.Equal([FileOperation.Move, FileOperation.Delete], observer.Before);
        Assert.Equal(2, observer.Failures.Count);
        Assert.All(observer.Failures, failure => Assert.IsType<InvalidOperationException>(failure));
        Assert.False(File.Exists(source));
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task ParallelRootsKeepTheirOwnPlans()
    {
        string first = Root();
        string second = Root();
        using var failing = new StorageFaultPlan(first, new StorageRule(FileOperation.Write, StorageEffect.Fail, ".bin", Occurrence: 3));
        using var passing = new StorageFaultPlan(second, new StorageRule(FileOperation.Write, StorageEffect.Fail, ".other"));
        var start = new Barrier(2);
        Task<int> Write(string root) => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait(TestContext.Current.CancellationToken);
            int failures = 0;
            for (int i = 0; i < 8; i++)
            {
                try { File.WriteAllBytes(Path.Combine(root, $"{i}.tmp"), []); WriteThrough(Path.Combine(root, $"{i}.bin")); }
                catch (IOException) { failures++; }
            }
            return failures;
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        int[] failures = await Task.WhenAll(Write(first), Write(second));
        Assert.Equal([1, 0], failures);
        // Every matching write counts; only the third fails.
        Assert.Equal(8, failing.HitCount(0));
        Assert.Equal(0, passing.HitCount(0));
        Assert.Equal(0, failing.OpenStreams);
        Assert.Equal(0, passing.OpenStreams);
    }

    [Fact]
    public void RegistrationIsVisibleToWorkerThreadsAndDisposalWithOpenStreamsStopsFaults()
    {
        string root = Root();
        string path = Path.Combine(root, "open.bin");
        var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Write, StorageEffect.Fail, ".bin", Occurrence: 2));
        Stream? output = null;
        var worker = new Thread(() =>
        {
            output = FileOpenRetry.Open(path, FileMode.Create, FileAccess.Write, FileShare.None);
            output.WriteByte(1);
        });
        worker.Start();
        worker.Join();
        Assert.NotNull(output);
        Assert.Equal(1, plan.OpenStreams);
        Assert.Equal(1, plan.HitCount(0));

        // Disposing the plan while a stream is open stops interception for that stream as well.
        plan.Dispose();
        Assert.Null(FileOperationInterception.Resolve(path));
        output.WriteByte(2);
        output.Dispose();
        Assert.Equal(0, plan.OpenStreams);
        Assert.Equal(1, plan.HitCount(0));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void SymbolicLinksCannotCarryFaultsOrReconciliationOutsideTheRoot()
    {
        // Creating links on Windows needs administrator rights or developer mode, which the validation machines have.
        string root = Root();
        string outside = Root();
        File.WriteAllBytes(Path.Combine(outside, "target"), [7]);
        Directory.CreateSymbolicLink(Path.Combine(root, "linked"), outside);
        File.CreateSymbolicLink(Path.Combine(root, "file"), Path.Combine(outside, "target"));
        var oracle = new DurabilityOracle(root);
        using var plan = new StorageFaultPlan(root, byteBudget: null, durability: oracle,
            new StorageRule(FileOperation.Delete, StorageEffect.Fail, "target"));

        Assert.Throws<IOException>(() => FileOpenRetry.Delete(Path.Combine(root, "linked", "target")));
        Assert.Equal(0, plan.HitCount(0));
        Assert.Throws<IOException>(() => ChaosRoots.RequireOwned(Path.Combine(root, "linked")));

        oracle.CaptureBaseline();
        Assert.Throws<IOException>(() => oracle.PowerLoss(PowerLossMode.Aggressive));
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(Path.Combine(outside, "target")));
    }

    /// <summary>
    /// A registered plan whose rules never match must not change what an index workload does:
    /// the same files and bytes, the same counter deltas, the same search results and no residue.
    /// </summary>
    [Fact]
    public void UnmatchedRegistrationLeavesTheWorkloadUnchanged()
    {
        var unregistered = Workload(Root(), register: false);
        var registered = Workload(Root(), register: true);
        Assert.Equal(unregistered.Files, registered.Files);
        Assert.Equal(unregistered.Counters, registered.Counters);
        Assert.Equal(unregistered.Hits, registered.Hits);
        Assert.Equal(0, registered.OpenStreams);
        Assert.DoesNotContain(registered.Files, file => file.Name.EndsWith(".tmp", StringComparison.Ordinal) ||
            file.Name.EndsWith(".pending", StringComparison.Ordinal));
    }

    private static WorkloadResult Workload(string root, bool register)
    {
        using var plan = register
            ? new StorageFaultPlan(root, new StorageRule(FileOperation.Write, StorageEffect.Fail, ".never"),
                new StorageRule(FileOperation.Move, StorageEffect.Fail, ".never"),
                new StorageRule(FileOperation.SyncDirectory, StorageEffect.Fail, ".never"))
            : null;
        var before = FileSystemDiagnostics.GetSnapshot();
        using (var writer = new IndexWriter(new MMapDirectory(root), ChaosIndexes.Config()))
        {
            foreach (string id in new[] { "a", "b", "c" })
            {
                ChaosIndexes.Add(writer, id);
                writer.Commit();
            }
            writer.DeleteDocuments(new TermQuery("id", "b"));
            writer.Commit();
        }
        var after = FileSystemDiagnostics.GetSnapshot();
        // The content token and analysis identities are random per writer, so commit files are compared by name.
        var files = Directory.EnumerateFiles(root).Order(StringComparer.Ordinal)
            .Select(file => new WorkloadFile(Path.GetFileName(file),
                Path.GetFileName(file).StartsWith("segments_", StringComparison.Ordinal) ? "" : Convert.ToHexString(File.ReadAllBytes(file))))
            .ToArray();
        var counters = new[]
        {
            after.FilesCreated - before.FilesCreated, after.RetryCount - before.RetryCount,
            after.FileSyncCount - before.FileSyncCount, after.DirectorySyncAttemptCount - before.DirectorySyncAttemptCount
        };
        int[] hits = new[] { "a", "b", "c" }.Select(id => ChaosIndexes.Hits(root, id)).ToArray();
        Assert.Null(plan?.ObservationFailure);
        return new(files, counters, hits, plan?.OpenStreams ?? 0);
    }

    private sealed record WorkloadFile(string Name, string Bytes);

    private sealed record WorkloadResult(WorkloadFile[] Files, long[] Counters, int[] Hits, int OpenStreams);

    private sealed class ThrowingObserver : IFileOperationObserver
    {
        internal List<FileOperation> Before { get; } = [];
        internal List<Exception> Failures { get; } = [];
        void IFileOperationObserver.Before(FileOperation operation, string path) => Before.Add(operation);
        public void Completed(FileOperation operation, string path, string? source = null) =>
            throw new InvalidOperationException("Observer failure after " + operation);
        public void ReportFailure(Exception exception) => Failures.Add(exception);
        public IEnumerable<string> Enumerate(string path, IEnumerable<string> entries) => entries;
        public Stream Wrap(string path, FileStream stream) => stream;
    }

    #endregion

    private static void WriteThrough(string path)
    {
        using var output = FileOpenRetry.Open(path, FileMode.Create, FileAccess.Write, FileShare.None);
        output.WriteByte(1);
    }

    private static string[] Snapshot(string root) => Directory.EnumerateFiles(root).Order(StringComparer.Ordinal)
        .Select(file => $"{Path.GetFileName(file)}={Convert.ToHexString(File.ReadAllBytes(file))}").ToArray();
}
