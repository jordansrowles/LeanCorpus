using Rowles.LeanCorpus.Tests.Shared.Chaos;
using Rowles.LeanCorpus.Tests.Shared.Concurrency;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Store;

[Category(TestCategory.Chaos)]
[Area(TestArea.Store)]
[Collection(FileSystemCounterCollection.Name)]
public sealed partial class StorageFaultTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    private string Root()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void ByteBudgetIsSharedAcrossHandles(int budget)
    {
        string root = Root();
        using var plan = new StorageFaultPlan(root, byteBudget: budget, durability: null);
        string first = Path.Combine(root, "first");
        string second = Path.Combine(root, "second");
        using (var output = FileOpenRetry.Open(first, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var other = FileOpenRetry.Open(second, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Assert.Equal(2, plan.OpenStreams);
            if (budget == 3)
                output.Write([1, 2, 3]);
            else
                Assert.Throws<IOException>(() => output.Write([1, 2, 3]));
            Assert.Throws<IOException>(() => other.WriteByte(4));
        }
        Assert.Equal(0, plan.OpenStreams);
        Assert.Equal(0L, plan.RemainingBytes);
        Assert.Equal(new byte[] { 1, 2, 3 }[..budget], File.ReadAllBytes(first));
        Assert.Empty(File.ReadAllBytes(second));
    }

    public static TheoryData<bool, bool, bool, PowerLossMode> PowerLossCases()
    {
        var data = new TheoryData<bool, bool, bool, PowerLossMode>();
        foreach (bool durableFlush in new[] { false, true })
        foreach (bool syncFile in new[] { false, true })
        foreach (bool publishRename in new[] { false, true })
        foreach (var mode in new[] { PowerLossMode.Normal, PowerLossMode.Aggressive })
            data.Add(durableFlush, syncFile, publishRename, mode);
        return data;
    }

    [Theory]
    [MemberData(nameof(PowerLossCases))]
    public void PowerLossSeparatesDataAndRenameBarriers(bool durableFlush, bool syncFile, bool publishRename, PowerLossMode mode)
    {
        string root = Root();
        string source = Path.Combine(root, "pending");
        string destination = Path.Combine(root, "published");
        var oracle = new DurabilityOracle(root);
        using var plan = new StorageFaultPlan(root, byteBudget: null, durability: oracle);
        using var platform = PlatformFileSystem.OverrideForTesting(new CountingPlatform());
        using (var output = FileOpenRetry.Open(source, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            output.Write([1, 2, 3]);
            output.SetLength(2);
            if (durableFlush)
                FileOpenRetry.FlushToDisk(output);
            else
                output.Flush();
        }
        if (syncFile)
            PlatformFileSystem.SyncFile(source);
        Assert.Equal(DirectorySyncResult.Succeeded, PlatformFileSystem.SyncDirectory(root));
        FileOpenRetry.Move(source, destination);
        if (publishRename)
            Assert.Equal(DirectorySyncResult.Succeeded, PlatformFileSystem.SyncDirectory(root));
        Assert.Null(plan.ObservationFailure);
        Assert.Equal(0, plan.OpenStreams);
        oracle.PowerLoss(mode);
        // The first barrier published the source name; only the second publishes the rename.
        bool renamed = mode == PowerLossMode.Normal || publishRename;
        string recovered = renamed ? destination : source;
        Assert.False(File.Exists(renamed ? source : destination));
        // A published name without synced data survives empty: the data barrier is separate.
        Assert.Equal(durableFlush || syncFile ? new byte[] { 1, 2 } : [], File.ReadAllBytes(recovered));
    }

    [Theory]
    [InlineData("Truncate")]
    [InlineData("Corrupt")]
    [InlineData("Delete")]
    public void PostWriteFaultSelectsTheRelativePathAndByteRange(string effect)
    {
        string root = Root();
        using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Write,
            Enum.Parse<StorageEffect>(effect), ".bin", Bytes: 1, RelativePath: "hit.bin", Start: 1, End: 2));
        foreach (string name in new[] { "miss.bin", "hit.bin" })
        {
            using var output = FileOpenRetry.Open(Path.Combine(root, name), FileMode.Create, FileAccess.Write, FileShare.None);
            output.WriteByte(2);
            output.WriteByte(4);
            output.WriteByte(6);
        }
        Assert.Equal(1, plan.HitCount(0));
        Assert.Equal(new byte[] { 2, 4, 6 }, File.ReadAllBytes(Path.Combine(root, "miss.bin")));
        string path = Path.Combine(root, "hit.bin");
        if (effect == "Delete")
            Assert.False(File.Exists(path));
        else
            Assert.Equal(effect == "Truncate" ? new byte[] { 2 } : new byte[] { 2, 5, 6 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void ShuffledEnumerationReplaysFromTheSameSeed()
    {
        string root = Root();
        for (int i = 0; i < 12; i++)
            File.WriteAllBytes(Path.Combine(root, $"{i}.bin"), []);
        string[] Replay()
        {
            using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Enumerate, StorageEffect.Shuffle, "", Bytes: 42));
            return FileOpenRetry.EnumerateFiles(root, "*.bin").ToArray();
        }
        var files = Replay();
        Assert.Equal(files, Replay());
        var expected = Directory.GetFiles(root).Order(StringComparer.Ordinal).ToArray();
        Assert.NotEqual(expected, files);
        Assert.Equal(expected, files.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryAndUnmatchedWritesPreserveTheTrackedStream(bool register)
    {
        string root = Root();
        using var plan = register ? new StorageFaultPlan(root, new StorageRule(FileOperation.Write, StorageEffect.Fail, ".other")) : null;
        string path = Path.Combine(root, "segment");
        using (var output = FileOpenRetry.CreateTrackedIndexFile(path))
        {
            Assert.IsAssignableFrom<FileStream>(output);
            output.Write([1, 2, 3]);
            FileOpenRetry.FlushToDisk(output);
        }
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        DirtyFileTracker.Forget(path);
    }

    [Fact]
    public void PartialWritePersistsOnlyTheSelectedPrefix()
    {
        string root = Root();
        using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Write, StorageEffect.PartialWrite, ".pending", Bytes: 2));
        string path = Path.Combine(root, "marker.pending");
        using (var output = FileOpenRetry.CreateTrackedIndexFile(path))
            Assert.Throws<IOException>(() => output.Write([1, 2, 3, 4]));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
        DirtyFileTracker.Forget(path);
    }

    [Fact]
    public void MoreSpecificRegistrationWinsAndDisposalStopsInterception()
    {
        string root = Root();
        string child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
        using var parent = new StorageFaultPlan(root, new StorageRule(FileOperation.Open, StorageEffect.Deny, ".tmp"));
        Assert.Throws<InvalidOperationException>(() => new StorageFaultPlan(root));
        string path = Path.Combine(child, "test.tmp");
        using (var nested = new StorageFaultPlan(child))
        {
            using var output = FileOpenRetry.CreateTrackedIndexFile(path);
            output.WriteByte(1);
            Assert.Null(FileOperationInterception.Resolve(Path.Combine(root, "..", "outside.tmp")));
        }
        Assert.Throws<UnauthorizedAccessException>(() => FileOpenRetry.CreateTrackedIndexFile(path));
        DirtyFileTracker.Forget(path);
        parent.Dispose();
        Assert.Null(FileOperationInterception.Resolve(path));
    }

    [Fact]
    public void CheckpointFaultCannotInterruptPublication()
    {
        string root = Root();
        using var directory = new MMapDirectory(root);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = true });
        var fault = new IOException("Observer failure");
        using var observer = writer.RegisterCheckpointObserver(point =>
        {
            if (point == StoreCheckpoint.AfterCommitPublication)
                throw fault;
        });
        var document = new LeanDocument();
        document.Add(new StringField("id", "first", true));
        writer.AddDocument(document);
        writer.Commit();
        Assert.Same(fault, observer.Failure);
        Assert.True(writer.CurrentCommitGeneration > 0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FailedMarkerMovePreservesTheLastPublishedGeneration(bool durable, bool compound)
    {
        string root = Root();
        using var directory = new MMapDirectory(root);
        var config = new IndexWriterConfig { DurableCommits = durable, UseCompoundFile = compound };
        if (ChaosTrace.Verbose)
            config.StoreTraceLevel = StoreTraceLevel.Checkpoints;
        int generation;
        using (var writer = new IndexWriter(directory, config))
        {
            var first = new LeanDocument();
            first.Add(new StringField("id", "first", true));
            writer.AddDocument(first);
            writer.Commit();
            generation = writer.CurrentCommitGeneration;
            long token = writer.CurrentContentToken;
            var second = new LeanDocument();
            second.Add(new StringField("id", "second", true));
            writer.AddDocument(second);
            using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Move, StorageEffect.Fail,
                $"segments_{generation + 1}", After: StoreCheckpoint.BeforeCommitPublication));
            using var observer = writer.RegisterCheckpointObserver(plan.Reach);
            try
            {
                Assert.ThrowsAny<IOException>(() => writer.Commit());
                Assert.Null(observer.Failure);
                Assert.Equal(generation, writer.CurrentCommitGeneration);
                Assert.Equal(token, writer.CurrentContentToken);
            }
            catch
            {
                TestContext.Current.AddAttachment("Chaos trace", plan.Trace);
                if (ChaosTrace.Verbose)
                    TestContext.Current.AddAttachment("Store checkpoints", string.Join(Environment.NewLine,
                        writer.CaptureStoreDiagnostics().Trace.Select(entry => entry.Checkpoint)));
                throw;
            }
            writer.Rollback();
        }
        using var reopened = new IndexWriter(new MMapDirectory(root), config);
        Assert.Equal(generation, reopened.CurrentCommitGeneration);
    }

    [Fact]
    public void SyncRetriesRemainInThePlatformLayer()
    {
        string root = Root();
        string path = Path.Combine(root, "data");
        var platform = new CountingPlatform();
        using var plan = new StorageFaultPlan(root,
            new StorageRule(FileOperation.SyncFile, StorageEffect.Sharing, "data"),
            new StorageRule(FileOperation.SyncFile, StorageEffect.Sharing, "data", Occurrence: 2));
        int delays = 0;
        PlatformFileSystem.SyncFile(platform, path, _ => delays++);
        Assert.Equal(2, delays);
        Assert.Equal(1, platform.Successes);
    }

    [Fact]
    public void DisabledLookupDoesNotAllocate()
    {
        string path = Path.Combine(Root(), "probe");
        // Run in a collection isolated from other registration tests.
        for (int i = 0; i < 1000; i++)
            FileOperationInterception.Resolve(path);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
            FileOperationInterception.Resolve(path);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, bytes);
    }

    [Theory]
    [InlineData("Sharing")]
    [InlineData("Locked")]
    [InlineData("DeletePending")]
    public void WindowsRetriesTransientOpenFailures(string effect)
    {
        if (!OperatingSystem.IsWindows())
            return;

        string root = Root();
        string path = Path.Combine(root, "reader");
        File.WriteAllBytes(path, [42]);
        using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Open,
            Enum.Parse<StorageEffect>(effect), "reader"));
        using var stream = FileOpenRetry.OpenRead(path);
        Assert.Equal(42, stream.ReadByte());
        Assert.Equal(2, plan.HitCount(0));
    }

    [Fact]
    public async Task RealWindowsSharingViolationClearsDuringRetry()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string root = Root();
        string path = Path.Combine(root, "contended");
        File.WriteAllBytes(path, [42]);
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Open, StorageEffect.Block,
            "contended", Occurrence: 2));
        await using var schedule = new DeterministicSchedule<FileOperation>(plan, TimeSpan.FromSeconds(15));
        plan.Schedule = schedule;
        schedule.Pause(new(FileOperation.Open));
        Task<int> opening = Task.Run(() =>
        {
            using var stream = FileOpenRetry.OpenRead(path);
            return stream.ReadByte();
        }, TestContext.Current.CancellationToken);
        schedule.Track(opening);
        await schedule.WaitAsync(new(FileOperation.Open), TestContext.Current.CancellationToken);
        exclusive.Dispose();
        schedule.Resume(new(FileOperation.Open));
        Assert.Equal(42, await opening);
    }

    [Fact]
    public void ReadRulesCanReturnAShortPrefixWithoutLosingTheTail()
    {
        string root = Root();
        string path = Path.Combine(root, "input");
        File.WriteAllBytes(path, [1, 2, 3]);
        using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Read, StorageEffect.ShortRead, "input", Bytes: 1));
        using var stream = FileOpenRetry.OpenRead(path);
        var bytes = new byte[3];
        Assert.Equal(1, stream.Read(bytes));
        stream.ReadExactly(bytes.AsSpan(1));
        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
    }

    [Fact]
    public async Task LastLeaseDrainsAfterPublicationWhileOldReaderRemainsUsable()
    {
        string root = Root();
        using var directory = new MMapDirectory(root);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            UseCompoundFile = true,
            MergePolicy = NoMergePolicy.Instance
        });
        void Publish(string id)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", id, true));
            writer.AddDocument(document);
            writer.Commit();
        }
        Publish("first");
        using var readers = new MMapDirectory(root);
        using var old = new IndexSearcher(readers);
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(1, old.Search(new TermQuery("id", "first"), 2, token).TotalHits);
        using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Open, StorageEffect.Deny, "blocked.bin"));
        Assert.Throws<UnauthorizedAccessException>(() => FileOpenRetry.Open(
            Path.Combine(root, "blocked.bin"), FileMode.Create, FileAccess.Write, FileShare.None));
        var options = new StoreSnapshotOptions { IncludeFiles = true, IncludePaths = true };
        var compound = Assert.Single(readers.CaptureDiagnostics(options).Files, file => file.IsCompound);
        Assert.Equal(1, compound.MappingOwners);
        Assert.True(compound.SharedSlices > 0);
        Publish("second");
        Assert.Equal(0, old.Search(new TermQuery("id", "second"), 2, token).TotalHits);
        using var current = new IndexSearcher(new MMapDirectory(root));
        Assert.Equal(1, current.Search(new TermQuery("id", "second"), 2, token).TotalHits);

        const string name = "pending.bin";
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, [42]);
        using var input = readers.OpenInput(name);
        readers.DeleteFile(name);
        await using var schedule = new DeterministicSchedule<IndexInputCleanupStage>(input, TimeSpan.FromSeconds(10));
        schedule.Pause(new(IndexInputCleanupStage.ReleaseFileLease));
        input.CleanupStageTestHook = stage => schedule.Hit(input, stage);
        Task worker = Task.Run(input.Dispose, token);
        schedule.Track(worker);
        try
        {
            await schedule.WaitAsync(new(IndexInputCleanupStage.ReleaseFileLease), token);
            var pending = Assert.Single(readers.CaptureDiagnostics(options).Files, file => file.FileName == name);
            Assert.True(pending.DeletePending);
            Assert.Equal(1, pending.Leases);
            Assert.True(File.Exists(path));
            Assert.Equal(1, old.Search(new TermQuery("id", "first"), 2, token).TotalHits);
        }
        finally
        {
            schedule.Resume(new(IndexInputCleanupStage.ReleaseFileLease));
        }
        await worker;
        Assert.DoesNotContain(readers.CaptureDiagnostics(options).Files, file => file.FileName == name);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("WindowsContention")]
    [InlineData("Antivirus")]
    [InlineData("LowDisk")]
    [InlineData("SlowStorage")]
    [InlineData("Durability")]
    [InlineData("Hostile")]
    public void SeededProfilesFreezeBeforeOpeningFiles(string name)
    {
        var profile = Enum.Parse<StorageProfile>(name);
        var scenario = StorageScenario.Create(profile, 37, ".data");
        var replay = StorageScenario.Create(profile, 37, ".data");
        Assert.Equal(scenario.Budget, replay.Budget);
        Assert.Equal(scenario.Rules, replay.Rules);
        // The frozen plan survives the replay envelope exactly.
        var envelope = ChaosReplayEnvelope.Parse(new ChaosReplayEnvelope(1, new("storage", name, "37"), [], [])
        {
            Kind = ChaosReplayKind.Storage,
            Io = scenario.ToPlan()
        }.Serialise());
        var restored = StorageScenario.FromPlan(envelope.Io!);
        Assert.Equal(scenario.Budget, restored.Budget);
        Assert.Equal(scenario.Rules, restored.Rules);
        string root = Root();
        string path = Path.Combine(root, "fixture.data");
        using var plan = new StorageFaultPlan(root, scenario.Budget, null, scenario.Rules);
        Stream Create() => FileOpenRetry.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (profile is StorageProfile.WindowsContention or StorageProfile.Antivirus)
        {
            var error = Assert.Throws<IOException>(Create);
            Assert.Equal(profile == StorageProfile.WindowsContention ? 32 : 33, error.HResult & 0xffff);
            Assert.False(File.Exists(path));
            return;
        }
        using (var output = Create())
        {
            if (profile == StorageProfile.LowDisk)
                Assert.Throws<IOException>(() => output.Write(new byte[8]));
            else
                output.Write(new byte[8]);
            output.Flush();
        }
        if (profile == StorageProfile.LowDisk)
            Assert.Equal(scenario.Budget, new FileInfo(path).Length);
        else if (profile == StorageProfile.Durability)
            Assert.Throws<IOException>(() => PlatformFileSystem.SyncFile(path));
        else if (profile == StorageProfile.Hostile)
            Assert.Equal(1, File.ReadAllBytes(path).Sum(value => value));
        else
            Assert.Equal(1, plan.HitCount(0));
    }

    [Fact]
    public void FaultsSurviveTheBoundedCheckpointHistory()
    {
        var trace = new ChaosTrace();
        trace.Record("failure", fault: true);
        for (int i = 0; i < 100; i++)
            trace.Record($"checkpoint {i}");
        var entries = trace.Snapshot().Split(Environment.NewLine);
        Assert.Equal(65, entries.Length);
        Assert.Equal("1 failure", entries[0]);
        Assert.Equal("101 checkpoint 99", entries[^1]);
    }

    private sealed class CountingPlatform : IPlatformFileSystem
    {
        internal int Successes;
        public void SyncFile(string path) => Successes++;
        public DirectorySyncResult SyncDirectory(string path) => DirectorySyncResult.Succeeded;
        public bool IsTransient(Exception exception) => exception.HResult == unchecked((int)0x80070020);
    }
}
