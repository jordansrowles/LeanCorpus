using Rowles.LeanCorpus.Tests.Shared.Concurrency;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Store;

[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Collection(MMapDirectoryCurrentDirectoryCollection.Name)]
public sealed class FileLifetimeRegistryLifecycleTests
{
    [Fact]
    public void DistinctDirectoryChurnReturnsRegistryToItsMeasuredBaseline()
    {
        int baseline = FileLifetimeRegistry.RegisteredDirectoryCount;
        string root = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "leancorpus-directory-churn", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (int index = 0; index < 256; index++)
            {
                string path = Path.Combine(root, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using (new MMapDirectory(path)) { }
                Assert.False(FileLifetimeRegistry.IsRegistered(path));
                Directory.Delete(path);
            }
            Assert.Equal(baseline, FileLifetimeRegistry.RegisteredDirectoryCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LastDirectoryOwnerWaitsForRetainedSnapshotAndSettlesDeferredDelete()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "leancorpus-directory-snapshot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        string filePath = Path.Combine(path, "retained.bin");
        File.WriteAllBytes(filePath, [1, 2, 3]);
        var directory = new MMapDirectory(path);
        var secondDirectory = new MMapDirectory(path);
        var state = directory.FileLifetimeStateForTesting;
        Assert.Same(state, secondDirectory.FileLifetimeStateForTesting);
        FileSnapshotLease snapshot = state.AcquireSnapshot(["retained.bin"]);
        try
        {
            state.Delete("retained.bin");
            directory.Dispose();
            Assert.Equal(1, FileLifetimeRegistry.GetDiagnostics(path).DirectoryOwners);
            secondDirectory.Dispose();
            Assert.True(FileLifetimeRegistry.IsRegistered(path));
            Assert.Equal(0, FileLifetimeRegistry.GetDiagnostics(path).DirectoryOwners);
            Assert.Equal(1, FileLifetimeRegistry.GetDiagnostics(path).FileLeases);

            snapshot.Dispose();
            Assert.False(File.Exists(filePath));
            Assert.False(FileLifetimeRegistry.IsRegistered(path));
        }
        finally
        {
            snapshot.Dispose();
            directory.Dispose();
            secondDirectory.Dispose();
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact(DisplayName = "Snapshot lease: threads that release it together release its files")]
    public void SnapshotReleasedByTwoThreads_ReleasesItsFiles()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "leancorpus-directory-release", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "shared.bin"), "Severn");
        using var directory = new MMapDirectory(path);
        var state = directory.FileLifetimeStateForTesting;
        FileSnapshotLease[] snapshots = [.. Enumerable.Range(0, 200_000).Select(_ => state.AcquireSnapshot(["shared.bin"]))];
        int[] reached = [-1, -1];
        try
        {
            Task.WaitAll(
                Task.Factory.StartNew(() => ReleaseAll(0), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default),
                Task.Factory.StartNew(() => ReleaseAll(1), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default));

            Assert.Equal(0, FileLifetimeRegistry.GetDiagnostics(path).FileLeases);
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }

        void ReleaseAll(int thread)
        {
            for (int i = 0; i < snapshots.Length; i++)
            {
                // Both threads release the same snapshot at the same moment.
                Volatile.Write(ref reached[thread], i);
                var wait = new SpinWait();
                while (Volatile.Read(ref reached[1 - thread]) < i)
                    wait.SpinOnce();
                snapshots[i].Dispose();
            }
        }
    }

    [Fact]
    public void FailedDeferredDeleteRemainsRegisteredUntilLaterCleanupSucceeds()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "leancorpus-directory-delete-failure", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        string filePath = Path.Combine(path, "retired.bin");
        File.WriteAllText(filePath, "old input");
        var directory = new MMapDirectory(path);
        var state = directory.FileLifetimeStateForTesting;
        FileLease lease = state.Acquire("retired.bin");
        try
        {
            state.Delete("retired.bin");
            File.Delete(filePath);
            Directory.CreateDirectory(filePath);
            lease.Dispose();
            directory.Dispose();
            Assert.True(FileLifetimeRegistry.IsRegistered(path));
            Assert.Equal(1, FileLifetimeRegistry.GetDiagnostics(path).PendingDeletes);

            Directory.Delete(filePath);
            File.WriteAllText(filePath, "replacement");
            state.CompletePendingDeletes();
            Assert.False(File.Exists(filePath));
            Assert.False(FileLifetimeRegistry.IsRegistered(path));
        }
        finally
        {
            lease.Dispose();
            directory.Dispose();
            if (Directory.Exists(filePath)) Directory.Delete(filePath);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task RegistrationDuringLastOwnerEvictionUsesOneReplacementState()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "leancorpus-directory-eviction-race", Guid.NewGuid().ToString("N"));
        var first = new MMapDirectory(path);
        var oldState = first.FileLifetimeStateForTesting;
        await using var schedule = new DeterministicSchedule<LifetimePoint>(oldState, TimeSpan.FromSeconds(10));
        schedule.Pause(new(LifetimePoint.Eviction));
        oldState.BeforeEvictionForTesting = () => schedule.Hit(oldState, LifetimePoint.Eviction);
        Task? disposing = null;
        MMapDirectory? second = null;
        try
        {
            disposing = Task.Run(first.Dispose, TestContext.Current.CancellationToken);
            schedule.Track(disposing);
            await schedule.WaitAsync(new(LifetimePoint.Eviction), TestContext.Current.CancellationToken);
            Thread? openingThread = null;
            Task<MMapDirectory> opening = Task.Factory.StartNew(() =>
            {
                Volatile.Write(ref openingThread, Thread.CurrentThread);
                return new MMapDirectory(path);
            }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // Let the eviction go on only once the second open is waiting for it.
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref openingThread)?.ThreadState.HasFlag(ThreadState.WaitSleepJoin) == true, TimeSpan.FromSeconds(10)));
            Assert.False(opening.IsCompleted);
            schedule.Resume(new(LifetimePoint.Eviction));
            await disposing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            second = await opening.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.NotSame(oldState, second.FileLifetimeStateForTesting);
            Assert.Same(second.FileLifetimeStateForTesting, FileLifetimeRegistry.ForDirectory(path));
            Assert.Equal(1, FileLifetimeRegistry.GetDiagnostics(path).DirectoryOwners);
        }
        finally
        {
            schedule.Resume(new(LifetimePoint.Eviction));
            oldState.BeforeEvictionForTesting = null;
            if (disposing is not null) await disposing;
            first.Dispose();
            second?.Dispose();
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task QueuedFinaliserDeleteCannotRemoveARecreatedFile()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "leancorpus-finaliser-delete-aba", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        const string name = "segment.tmp";
        string filePath = Path.Combine(path, name);
        await File.WriteAllTextAsync(filePath, "retired generation", TestContext.Current.CancellationToken);
        var directory = new MMapDirectory(path);
        var state = directory.FileLifetimeStateForTesting;
        FileLease lease = state.Acquire(name);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback = new ManualResetEventSlim();
        state.BeforeFinaliserDeleteCallbackForTesting = () =>
        {
            callbackEntered.TrySetResult();
            Assert.True(releaseCallback.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        };
        state.AfterFinaliserDeleteCallbackForTesting = () => callbackFinished.TrySetResult();
        try
        {
            state.Delete(name);
            lease.ReleaseFromFinaliser();
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            state.PrepareForWrite(name);
            await File.WriteAllTextAsync(filePath, "new generation", TestContext.Current.CancellationToken);
            releaseCallback.Set();
            await callbackFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("new generation", await File.ReadAllTextAsync(filePath, TestContext.Current.CancellationToken));
        }
        finally
        {
            releaseCallback.Set();
            lease.Dispose();
            directory.Dispose();
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }
    private enum LifetimePoint { Eviction }
}
