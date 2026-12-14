using Rowles.LeanCorpus.Tests.Shared.Concurrency;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[Area(TestArea.Index)]
[Category(TestCategory.Unit)]
public sealed class DeterministicScheduleTests
{
    private enum Point { Pause, Release }

    [Fact]
    public async Task ResumingOneOccurrenceDoesNotReleaseTheNext()
    {
        await using var schedule = new DeterministicSchedule<Point>(this, TimeSpan.FromSeconds(10));
        schedule.Pause(new(Point.Pause));
        schedule.Pause(new(Point.Pause, 2));
        var first = schedule.HitAsync(this, Point.Pause).AsTask();
        schedule.Track(first);
        schedule.Resume(new(Point.Pause));
        await first;
        var second = schedule.HitAsync(this, Point.Pause).AsTask();
        schedule.Track(second);
        Assert.False(second.IsCompleted);
        schedule.Resume(new(Point.Pause, 2));
        await second;
    }

    [Fact]
    public async Task PreviouslyObservedReleaseSatisfiesALaterDependency()
    {
        await using var schedule = new DeterministicSchedule<Point>(this, TimeSpan.FromSeconds(10));
        schedule.Hit(this, Point.Release);
        schedule.PauseUntil(new(Point.Pause), new(Point.Release));
        var worker = schedule.HitAsync(this, Point.Pause).AsTask();
        schedule.Track(worker);
        Assert.True(worker.IsCompletedSuccessfully);
        await worker;
    }

    [Fact]
    public async Task OnlySelectedOwnerOperationAndOccurrencePause()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schedule = new DeterministicSchedule<Point>(this, TimeSpan.FromSeconds(10));
        schedule.PauseUntil(new(Point.Pause, 2, 7), new(Point.Release));
        schedule.Hit(new object(), Point.Pause, 7);
        schedule.Hit(this, Point.Pause, 6);
        schedule.Hit(this, Point.Pause, 7);
        Task worker = schedule.HitAsync(this, Point.Pause, 7, token).AsTask();
        schedule.Track(worker);
        await schedule.WaitAsync(new(Point.Pause, 2, 7), token);
        Assert.False(worker.IsCompleted);
        schedule.Hit(this, Point.Release);
        await worker;
    }

    [Fact]
    public async Task RejectsCyclesLockConflictsAndUnsafeFaults()
    {
        await using var schedule = new DeterministicSchedule<Point>(this, TimeSpan.FromSeconds(10));
        Assert.Throws<InvalidOperationException>(() => schedule.PauseUntil(new(Point.Pause), new(Point.Release), "writer", "writer"));
        schedule.PauseUntil(new(Point.Pause), new(Point.Release));
        Assert.Throws<InvalidOperationException>(() => schedule.PauseUntil(new(Point.Release), new(Point.Pause)));
        var allowed = new HashSet<Point> { Point.Release };
        Assert.Throws<InvalidOperationException>(() => schedule.Inject(new(Point.Pause), new IOException(), allowed));
        schedule.Inject(new(Point.Release), new IOException(), allowed);
        Assert.Throws<IOException>(() => schedule.Hit(this, Point.Release));
    }

    [Fact]
    public async Task DisposalReleasesBlockedWorkerAndPropagatesFailure()
    {
        var schedule = new DeterministicSchedule<Point>(this, TimeSpan.FromSeconds(10));
        schedule.PauseUntil(new(Point.Pause), new(Point.Release));
        var worker = schedule.HitAsync(this, Point.Pause).AsTask();
        schedule.Track(worker);
        schedule.Track(Task.FromException(new IOException()));
        await Assert.ThrowsAsync<IOException>(() => schedule.DisposeAsync().AsTask());
        Assert.True(worker.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task SynchronousHitsRespectCancellationAndDeadline()
    {
        await using var schedule = new DeterministicSchedule<Point>(this, TimeSpan.Zero);
        schedule.Pause(new(Point.Pause));
        schedule.Pause(new(Point.Pause, 2));
        Assert.ThrowsAny<OperationCanceledException>(() => schedule.Hit(this, Point.Pause, token: new CancellationToken(true)));
        var error = Assert.Throws<TimeoutException>(() => schedule.Hit(this, Point.Pause));
        Assert.Contains("Pause", error.Message);
    }

    [Fact]
    public async Task CancellationAndDeadlineAreDistinct()
    {
        await using var schedule = new DeterministicSchedule<Point>(this, TimeSpan.Zero);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => schedule.WaitAsync(new(Point.Pause), new CancellationToken(true)));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => schedule.WaitAsync(new(Point.Release), TestContext.Current.CancellationToken));
        Assert.Contains("Release", error.Message);
    }
}
