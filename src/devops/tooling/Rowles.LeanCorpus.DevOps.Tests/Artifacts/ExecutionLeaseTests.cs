using System.Runtime.ExceptionServices;
using Rowles.LeanCorpus.DevOps.Artifacts;

namespace Rowles.LeanCorpus.DevOps.Tests.Artifacts;

public sealed class ExecutionLeaseTests
{
    [Fact]
    public async Task AllowsIndependentCommandsToHoldSharedLeasesTogether()
    {
        using var root = TemporaryRoot.Create();

        await using var first = await ExecutionLease.AcquireSharedAsync(root.Path, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        await using var second = await ExecutionLease.AcquireSharedAsync(root.Path, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(ExecutionLeaseKind.Shared, first.Kind);
        Assert.Equal(ExecutionLeaseKind.Shared, second.Kind);
    }

    [Fact]
    public async Task ExclusivePromotionWaitsForExistingReadersAndBlocksNewReaders()
    {
        using var root = TemporaryRoot.Create();
        await using var reader = await ExecutionLease.AcquireSharedAsync(root.Path, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        // However long it waits, it never goes past a reader.
        await Assert.ThrowsAsync<TimeoutException>(() =>
            ExecutionLease.AcquireExclusiveAsync(root.Path, TimeSpan.FromMilliseconds(600), TestContext.Current.CancellationToken));
        using var promotionCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var promotion = ExecutionLease.AcquireExclusiveAsync(root.Path, TimeSpan.FromSeconds(30), promotionCancellation.Token);

        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(promotion.IsCompleted);
        await reader.DisposeAsync();
        await using var exclusive = await promotion;

        var blockedReader = ExecutionLease.AcquireSharedAsync(root.Path, TimeSpan.FromMilliseconds(150), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<TimeoutException>(() => blockedReader);
        Assert.Equal(ExecutionLeaseKind.Exclusive, exclusive.Kind);
    }

    [Fact]
    public async Task ReportsTheExclusiveHolderOnceWhileWaiting()
    {
        using var root = TemporaryRoot.Create();
        await using var holder = await ExecutionLease.AcquireExclusiveAsync(root.Path, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var messages = new List<string>();

        await Assert.ThrowsAsync<TimeoutException>(() => ExecutionLease.AcquireExclusiveAsync(
            root.Path, TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken, messages.Add));

        var message = Assert.Single(messages);
        Assert.Contains("exclusive DevOps execution lease", message, StringComparison.Ordinal);
        Assert.Contains($"process {Environment.ProcessId}", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoesNotReportWhenTheLeaseIsFree()
    {
        using var root = TemporaryRoot.Create();
        var messages = new List<string>();

        await using var lease = await ExecutionLease.AcquireExclusiveAsync(
            root.Path, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken, messages.Add);

        Assert.Empty(messages);
    }

    [Fact]
    public async Task RemovesExclusiveGateAfterTimeoutAndHonoursCancellation()
    {
        using var root = TemporaryRoot.Create();
        await using var reader = await ExecutionLease.AcquireSharedAsync(root.Path, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            ExecutionLease.AcquireExclusiveAsync(root.Path, TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(root.Path, "promotion.lock", SearchOption.AllDirectories));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExecutionLease.AcquireExclusiveAsync(root.Path, TimeSpan.FromSeconds(30), cancellation.Token));
        Assert.Empty(Directory.GetFiles(root.Path, "promotion.lock", SearchOption.AllDirectories));

        var acquired = await ExecutionLease.AcquireSharedAsync(root.Path, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        await acquired.DisposeAsync();
    }

    [Fact]
    public async Task CancelledMarkerCreationLeavesNoMarkerBehind()
    {
        // A cancelled write after the marker file exists must not leave an orphaned marker: an
        // orphaned promotion gate blocks every later shared lease until it times out.
        using var root = TemporaryRoot.Create();
        string path = Path.Combine(root.Path, "promotion.lock");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecutionLease.CreateMarkerAsync(path, cancellation.Token));
        Assert.False(File.Exists(path));

        await ExecutionLease.CreateMarkerAsync(path, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task AcquiresExclusiveLeaseWhenHolderReleasesBetweenCollisionAndCatchFilter()
    {
        using var root = TemporaryRoot.Create();
        await using var holder = await ExecutionLease.AcquireExclusiveAsync(
            root.Path, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var markerPath = Path.Combine(root.Path, "artifacts", "devops", "leases", "promotion.lock");
        int releaseCount = 0;
        void ReleaseHolder(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (args.Exception is IOException && args.Exception.Message.Contains(markerPath, StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref releaseCount, 1, 0) == 0)
            {
                // Release only this test's lease, after CreateNew fails and before its filter runs.
                holder.Dispose();
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += ReleaseHolder;
        try
        {
            await using var acquired = await ExecutionLease.AcquireExclusiveAsync(
                root.Path, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            Assert.Equal(1, releaseCount);
            Assert.Equal(ExecutionLeaseKind.Exclusive, acquired.Kind);
            Assert.True(File.Exists(markerPath));
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= ReleaseHolder;
        }

        Assert.False(File.Exists(markerPath));
    }

    [Fact]
    public void MarkerWriterLockDoesNotConflictWithAConcurrentReader()
    {
        // On Unix, CreateNew creates the marker before it takes its advisory lock. A reader that
        // opens the new file in that gap holds a shared lock; an exclusive writer lock then fails
        // and .NET leaves the empty marker behind, blocking every later lease until timeout.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows creates and locks the marker atomically.");
        using var root = TemporaryRoot.Create();
        var markerPath = Path.Combine(root.Path, "promotion.lock");
        File.WriteAllBytes(markerPath, []);

        using var reader = ExecutionLease.OpenMarkerForRead(markerPath);
        using var writer = ExecutionLease.OpenMarkerForWrite(markerPath, FileMode.Open);

        Assert.True(writer.CanWrite);
    }

    [Theory]
    [InlineData(17, true)]
    [InlineData(unchecked((int)0x80070050), true)]
    [InlineData(unchecked((int)0x800700B7), true)]
    [InlineData(unchecked((int)0x80131620), false)]
    [InlineData(unchecked((int)0x80070070), false)]
    [InlineData(unchecked((int)0x80070011), false)]
    public void DistinguishesMarkerCollisionsFromOtherErrorsAfterMarkerDisappears(int hresult, bool expected)
    {
        using var root = TemporaryRoot.Create();
        var markerPath = Path.Combine(root.Path, "promotion.lock");

        Assert.False(File.Exists(markerPath));
        Assert.Equal(expected, ExecutionLease.IsMarkerContention(new IOException("Marker creation failed.", hresult), markerPath));
    }

    private sealed class TemporaryRoot : IDisposable
    {
        internal TemporaryRoot(string path) => Path = path;

        public string Path { get; }

        public static TemporaryRoot Create()
        {
            var path = RepositoryTemporaryStorage.NewPath("devops-tests", "DevOps lease ");
            Directory.CreateDirectory(path);
            return new TemporaryRoot(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
