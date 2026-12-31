using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Tests.Core.Index;
[Category(TestCategory.Unit)]
[Area(TestArea.Index)]
public sealed class BoundedLruCacheTests
{
    [Fact(DisplayName = "Segment Reader Cache: Least Recently Used Inactive Entry Is Evicted")]
    public void Acquire_OverCapacity_EvictsLeastRecentlyUsedInactiveEntry()
    {
        using var cache = new BoundedLruCache<string, TestState>(2, StringComparer.Ordinal);
        var a = new TestState();
        var b = new TestState();
        var c = new TestState();

        using (cache.Acquire("a", () => a)) { }
        using (cache.Acquire("b", () => b)) { }
        using (cache.Acquire("a", () => throw new InvalidOperationException())) { }
        using (cache.Acquire("c", () => c)) { }

        Assert.False(a.Disposed);
        Assert.True(b.Disposed);
        Assert.False(c.Disposed);
        Assert.Equal(2, cache.Count);
    }

    [Fact(DisplayName = "Segment Reader Cache: Active Lease Is Protected Until Release")]
    public void Acquire_ActiveEntry_ProtectsEntryUntilRelease()
    {
        using var cache = new BoundedLruCache<string, TestState>(1, StringComparer.Ordinal);
        var a = new TestState();
        var b = new TestState();

        var leaseA = cache.Acquire("a", () => a);
        var leaseB = cache.Acquire("b", () => b);
        Assert.Equal(2, cache.Count);
        Assert.False(a.Disposed);

        leaseB.Dispose();
        Assert.Equal(1, cache.Count);
        Assert.True(b.Disposed);
        Assert.False(a.Disposed);
        leaseA.Dispose();
    }

    [Fact(DisplayName = "Segment Reader Cache: Copied Lease Releases Only Once")]
    public void Acquire_CopiedLease_ReleasesOnlyOnce()
    {
        using var cache = new BoundedLruCache<string, TestState>(1, StringComparer.Ordinal);
        var state = new TestState();
        var first = cache.Acquire("a", () => state);
        var second = cache.Acquire("a", () => state);
        var firstCopy = first;

        firstCopy.Dispose();
        first.Dispose();
        cache.Dispose();

        Assert.False(state.Disposed);

        second.Dispose();
        Assert.True(state.Disposed);
    }

    [Fact(DisplayName = "Segment Reader Cache: Copied Detached Lifetime Lease Releases Only Once")]
    public void DetachedLifetimeLease_CopiedLease_ReleasesOnlyOnce()
    {
        using var cache = new BoundedLruCache<string, TestState>(1, StringComparer.Ordinal);
        var state = new TestState();
        var first = cache.Acquire("a", () => state);
        var lifetimeLease = first.Detach();
        var lifetimeCopy = lifetimeLease;
        var second = cache.Acquire("a", () => state);

        first.Dispose();
        lifetimeCopy.Dispose();
        lifetimeLease.Dispose();
        cache.Dispose();

        Assert.False(state.Disposed);

        second.Dispose();
        Assert.True(state.Disposed);
    }

    [Fact(DisplayName = "Segment Reader Cache: Evicted Entry Reloads")]
    public void Acquire_EvictedEntry_Reloads()
    {
        using var cache = new BoundedLruCache<string, TestState>(1, StringComparer.Ordinal);
        using (cache.Acquire("a", static () => new TestState())) { }
        using (cache.Acquire("b", static () => new TestState())) { }
        using (cache.Acquire("a", static () => new TestState())) { }

        Assert.Equal(3, cache.LoadCount);
        Assert.Equal(1, cache.Count);
    }

    [Fact(DisplayName = "Segment Reader Cache: Weighted Entry Stays Leased Then Evicts Over Budget")]
    public void Acquire_WeightedEntry_OverBudgetStateWaitsForLastLeaseThenEvicts()
    {
        using var cache = new BoundedLruCache<string, TestState>(
            4,
            StringComparer.Ordinal,
            maxRetainedBytes: 100,
            resourceUsageSelector: static state => new SegmentReaderCacheResourceUsage(
                0, 0, 0, 0, 0, 0, 0, 0, 0, state.RetainedBytes));
        var state = new TestState(retainedBytes: 120);

        var lease = cache.Acquire("large", () => state);
        var second = cache.Acquire("large", () => throw new InvalidOperationException("The entry was not kept."));
        var whileLeased = cache.Metrics;
        Assert.Equal(1, whileLeased.EntryCount);
        Assert.Equal(120, whileLeased.RetainedBytes);
        Assert.False(state.Disposed);

        lease.Dispose();
        Assert.False(state.Disposed);
        Assert.Equal(1, cache.Metrics.EntryCount);

        second.Dispose();

        var afterRelease = cache.Metrics;
        Assert.Equal(0, afterRelease.EntryCount);
        Assert.Equal(0, afterRelease.RetainedBytes);
        Assert.Equal(1, afterRelease.EvictionCount);
        Assert.True(state.Disposed);
    }

    [Fact(DisplayName = "Segment Reader Cache: A loaded entry is weighed when a lease ends, not when one starts")]
    public void LoadedEntry_IsWeighedOnRelease()
    {
        int weighed = 0;
        using var cache = new BoundedLruCache<string, TestState>(4, StringComparer.Ordinal, resourceUsageSelector: state =>
        {
            weighed++;
            return Usage(state);
        });
        var state = new TestState(retainedBytes: 10);

        var first = cache.Acquire("a", () => state);
        Assert.Equal((1, 10), (weighed, cache.Metrics.RetainedBytes));
        var second = cache.Acquire("a", NoLoad);
        Assert.Equal(1, weighed);

        state.RetainedBytes = 25;
        second.Dispose();
        // The other lease is still active, and a busy entry may never be without one.
        Assert.Equal((2, 25), (weighed, cache.Metrics.RetainedBytes));
        first.Dispose();
        Assert.Equal((3, 25), (weighed, cache.Metrics.RetainedBytes));
    }

    [Fact(DisplayName = "Segment Reader Cache: An entry that grew pushes out an unused one")]
    public void GrownEntry_EvictsUnusedEntryOnRelease()
    {
        using var cache = new BoundedLruCache<string, TestState>(4, StringComparer.Ordinal, maxRetainedBytes: 100, resourceUsageSelector: Usage);
        var idle = new TestState(retainedBytes: 40);
        var busy = new TestState(retainedBytes: 40);
        using (cache.Acquire("idle", () => idle)) { }
        using (cache.Acquire("busy", () => busy)) { }
        using var active = cache.Acquire("busy", NoLoad);

        using (cache.Acquire("busy", NoLoad))
            busy.RetainedBytes = 70;

        Assert.True(idle.Disposed);
        Assert.False(busy.Disposed);
        Assert.Equal((1, 70, 1), (cache.Metrics.EntryCount, cache.Metrics.RetainedBytes, cache.Metrics.EvictionCount));
    }

    [Fact(DisplayName = "Segment Reader Cache: An entry that is dropped while it is weighed counts for nothing")]
    public void EntryDroppedWhileWeighed_IsNotCounted()
    {
        int call = 0;
        Action? during = null;
        using var cache = new BoundedLruCache<string, TestState>(4, StringComparer.Ordinal, resourceUsageSelector: state =>
        {
            int number = ++call;
            if (number == 2)
                during!();
            return number == 3 ? throw new InvalidOperationException("resource accounting failed") : Usage(state);
        });
        var state = new TestState(retainedBytes: 50);
        var first = cache.Acquire("a", () => state);
        var second = cache.Acquire("a", NoLoad);
        // The first lease ends, fails to weigh the entry and drops it, while the second one is weighing it.
        during = () => Assert.Throws<InvalidOperationException>(first.Dispose);

        second.Dispose();

        Assert.Equal(3, call);
        Assert.Equal((0, 0), (cache.Metrics.EntryCount, cache.Metrics.RetainedBytes));
        Assert.Equal(1, state.DisposeCount);
    }

    [Fact(DisplayName = "Segment Reader Cache: Many threads never see a closed entry, and the total stays right")]
    public async Task ManyThreads_NeverSeeADisposedValue()
    {
        const int keys = 8;
        const int capacity = 3;
        var created = new System.Collections.Concurrent.ConcurrentBag<TestState>();
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        var cache = new BoundedLruCache<string, TestState>(capacity, StringComparer.Ordinal, resourceUsageSelector: Usage);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(thread => Task.Run(() =>
        {
            var random = new Random(thread); // NOSONAR: S2245, repeatable test data.
            for (int i = 0; i < 20_000; i++)
            {
                string key = random.Next(keys).ToString(System.Globalization.CultureInfo.InvariantCulture);
                using var lease = cache.Acquire(key, () =>
                {
                    var state = new TestState(name: key, retainedBytes: 1);
                    created.Add(state);
                    return state;
                });
                if (lease.Value.Disposed || lease.Value.Name != key)
                    failures.Add($"{key}: {lease.Value.Name}, disposed {lease.Value.Disposed}");
                lease.Value.RetainedBytes = 1 + random.Next(5);
                if (lease.Value.Disposed)
                    failures.Add($"{key}: disposed during the lease");
            }
        }, TestContext.Current.CancellationToken)));

        Assert.Empty(failures);
        // Each entry that is left is weighed once more, now that nothing changes it.
        TestState[] kept = [.. created.Where(static state => !state.Disposed)];
        Assert.Equal((capacity, capacity), (cache.Count, kept.Length));
        foreach (TestState state in kept)
            cache.Acquire(state.Name, NoLoad).Dispose();
        Assert.Equal(kept.Sum(static state => state.RetainedBytes), cache.Metrics.RetainedBytes);
        cache.Dispose();
        Assert.All(created, static state => Assert.Equal(1, state.DisposeCount));
        Assert.Equal(0, cache.Metrics.RetainedBytes);
    }

    private static SegmentReaderCacheResourceUsage Usage(TestState state) => new(0, 0, 0, 0, 0, 0, 0, 0, 0, state.RetainedBytes);

    private static TestState NoLoad() => throw new InvalidOperationException("The entry was not kept.");

    [Fact(DisplayName = "Segment Reader Cache: Concurrent First Load Runs Factory Once")]
    public async Task Acquire_ConcurrentFirstLoad_RunsFactoryOnce()
    {
        using var cache = new BoundedLruCache<string, TestState>(4, StringComparer.Ordinal);
        int loads = 0;
        using var ready = new CountdownEvent(16);

        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Factory.StartNew(() =>
        {
            ready.Signal();
            using var lease = cache.Acquire("shared", () =>
            {
                Interlocked.Increment(ref loads);
                Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));
                return new TestState();
            });
            Assert.NotNull(lease.Value);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(1, loads);
        Assert.Equal(1, cache.LoadCount);
    }

    [Fact(DisplayName = "Segment Reader Cache: Dispose Waits For Active Lease")]
    public void Dispose_ActiveLease_DisposesAfterRelease()
    {
        var cache = new BoundedLruCache<string, TestState>(1, StringComparer.Ordinal);
        var state = new TestState();
        var lease = cache.Acquire("a", () => state);

        cache.Dispose();
        Assert.False(state.Disposed);
        lease.Dispose();
        Assert.True(state.Disposed);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Acquire_EvictionDisposeFailure_DoesNotCancelSuccessfulAcquisition()
    {
        var reportedFailures = new List<AggregateException>();
        using var cache = new BoundedLruCache<string, TestState>(
            1, StringComparer.Ordinal, reportedFailures.Add);
        var evicted = new TestState(throwOnDispose: true, name: "evicted");
        using (cache.Acquire("evicted", () => evicted)) { }

        var loaded = new TestState();
        using var loadedLease = cache.Acquire("loaded", () => loaded);
        Assert.Same(loaded, loadedLease.Value);
        Assert.Equal(1, cache.Count);

        using var cachedLease = cache.Acquire("loaded", static () => throw new InvalidOperationException());
        Assert.Same(loaded, cachedLease.Value);

        loadedLease.Dispose();
        var cleanupFailure = Assert.Single(reportedFailures);
        Assert.Collection(cleanupFailure.InnerExceptions,
            exception => Assert.Equal("evicted", exception.Message));

        cachedLease.Dispose();
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void Acquire_ResourceUsageFailure_DisposesCreatedValueAndPreservesAccountingFailure()
    {
        var accountingFailure = new InvalidOperationException("resource accounting failed");
        var cleanupFailures = new List<AggregateException>();
        using var cache = new BoundedLruCache<string, TestState>(
            1,
            StringComparer.Ordinal,
            cleanupFailures.Add,
            resourceUsageSelector: _ => throw accountingFailure);
        var state = new TestState(throwOnDispose: true, name: "value disposal failed");

        Exception? failure = Record.Exception(() => cache.Acquire("state", () => state));

        Assert.Same(accountingFailure, failure);
        Assert.Equal(0, cache.Count);
        Assert.Equal(1, state.DisposeCount);
        Assert.Collection(Assert.Single(cleanupFailures).InnerExceptions,
            exception => Assert.Equal("value disposal failed", exception.Message));
    }

    [Fact]
    public void Release_ResourceUsageFailure_RetiresUntilOtherLeaseIsReleased()
    {
        var accountingFailure = new InvalidOperationException("resource accounting failed");
        int accountingCalls = 0;
        using var cache = new BoundedLruCache<string, TestState>(
            1,
            StringComparer.Ordinal,
            resourceUsageSelector: _ =>
            {
                if (Interlocked.Increment(ref accountingCalls) == 1)
                    return default;
                throw accountingFailure;
            });
        var state = new TestState();

        var activeLease = cache.Acquire("state", () => state);
        var otherLease = cache.Acquire("state", static () => throw new InvalidOperationException("unexpected second load"));
        Exception? failure = Record.Exception(otherLease.Dispose);

        Assert.Same(accountingFailure, failure);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, state.DisposeCount);

        activeLease.Dispose();

        Assert.Equal(1, state.DisposeCount);
    }

    [Fact]
    public void Acquire_ResourceUsageAndCleanupReporterFailures_PreserveAccountingFailure()
    {
        var accountingFailure = new InvalidOperationException("resource accounting failed");
        using var cache = new BoundedLruCache<string, TestState>(
            1,
            StringComparer.Ordinal,
            cleanupFailureReporter: _ => throw new InvalidOperationException("reporter failed"),
            resourceUsageSelector: _ => throw accountingFailure);
        var state = new TestState(throwOnDispose: true, name: "value disposal failed");

        Exception? failure = Record.Exception(() => cache.Acquire("state", () => state));

        Assert.Same(accountingFailure, failure);
        Assert.Equal(1, state.DisposeCount);
    }

    [Fact]
    public void LeaseRelease_ResourceUsageFailureReleasesAndDisposesValueOnce()
    {
        var accountingFailure = new InvalidOperationException("resource accounting failed");
        var cleanupFailures = new List<AggregateException>();
        int accountingCalls = 0;
        using var cache = new BoundedLruCache<string, TestState>(
            1,
            StringComparer.Ordinal,
            cleanupFailures.Add,
            resourceUsageSelector: _ =>
            {
                if (Interlocked.Increment(ref accountingCalls) == 1)
                    return default;
                throw accountingFailure;
            });
        var state = new TestState(throwOnDispose: true, name: "value disposal failed");
        var lease = cache.Acquire("state", () => state);
        var leaseCopy = lease;

        Exception? failure = Record.Exception(lease.Dispose);
        leaseCopy.Dispose();

        Assert.Same(accountingFailure, failure);
        Assert.Equal(0, cache.Count);
        Assert.Equal(1, state.DisposeCount);
        Assert.Collection(Assert.Single(cleanupFailures).InnerExceptions,
            exception => Assert.Equal("value disposal failed", exception.Message));
    }

    [Fact]
    public void Dispose_AttemptsEveryValueAndAggregatesFailures()
    {
        using var cache = new BoundedLruCache<string, TestState>(3, StringComparer.Ordinal);
        var first = new TestState(throwOnDispose: true, name: "first");
        var second = new TestState();
        var third = new TestState(throwOnDispose: true, name: "third");
        using (cache.Acquire("first", () => first)) { }
        using (cache.Acquire("second", () => second)) { }
        using (cache.Acquire("third", () => third)) { }

        var cleanupFailure = Assert.Throws<AggregateException>(() => cache.Dispose());

        Assert.Equal(2, cleanupFailure.InnerExceptions.Count);
        Assert.True(first.Disposed);
        Assert.True(second.Disposed);
        Assert.True(third.Disposed);
    }

    [Fact]
    public void Acquire_FactoryFailureLeavesUnrelatedEntryUsable()
    {
        using var cache = new BoundedLruCache<string, TestState>(2, StringComparer.Ordinal);
        var existing = new TestState();
        using (cache.Acquire("existing", () => existing)) { }

        Assert.Throws<InvalidOperationException>(() => cache.Acquire(
            "failed", static () => throw new InvalidOperationException("factory failure")));

        using var lease = cache.Acquire("existing", static () => throw new InvalidOperationException());
        Assert.Same(existing, lease.Value);
        Assert.Equal(1, cache.Count);
    }

    private sealed class TestState : IDisposable
    {
        private readonly bool _throwOnDispose;
        private readonly string _name;

        internal TestState(bool throwOnDispose = false, string name = "test state", long retainedBytes = 0)
        {
            _throwOnDispose = throwOnDispose;
            _name = name;
            RetainedBytes = retainedBytes;
        }

        internal string Name => _name;
        internal bool Disposed { get; private set; }
        internal int DisposeCount { get; private set; }
        internal long RetainedBytes { get; set; }

        public void Dispose()
        {
            DisposeCount++;
            Disposed = true;
            if (_throwOnDispose)
                throw new InvalidOperationException(_name);
        }
    }
}
