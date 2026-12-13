using Rowles.LeanCorpus.Tests.Shared.Concurrency;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Store;

[Category(TestCategory.Chaos)]
[Area(TestArea.Store)]
[Collection(FileSystemCounterCollection.Name)]
public sealed class StorageFaultTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    private string Root()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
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
            Assert.ThrowsAny<IOException>(() => writer.Commit());
            Assert.Null(observer.Failure);
            Assert.Equal(generation, writer.CurrentCommitGeneration);
            Assert.Equal(token, writer.CurrentContentToken);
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

    private sealed class CountingPlatform : IPlatformFileSystem
    {
        internal int Successes;
        public void SyncFile(string path) => Successes++;
        public DirectorySyncResult SyncDirectory(string path) => DirectorySyncResult.Succeeded;
        public bool IsTransient(Exception exception) => exception.HResult == unchecked((int)0x80070020);
    }
}
