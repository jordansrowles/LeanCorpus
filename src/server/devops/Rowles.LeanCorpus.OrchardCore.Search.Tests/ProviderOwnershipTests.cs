using System.Reflection;
using Microsoft.Extensions.Hosting;
using Rowles.LeanCorpus.OrchardCore.Search.Indexing;
using Rowles.LeanCorpus.OrchardCore.Search.Models;
using Rowles.LeanCorpus.OrchardCore.Search.Storage;

namespace Rowles.LeanCorpus.OrchardCore.Search.Tests;

[Area(TestArea.Orchard)]
public sealed class ProviderOwnershipTests
{
    [Fact]
    public async Task SynchronousHandleDisposalReleasesTheWriterForAnotherOwner()
    {
        await using var fixture = new ProviderFixture();
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        var first = new LeanCorpusIndexHandleCache.Entry(paths);
        Guid previous;
        using (var handle = first.Open(createIfMissing: true))
            previous = handle.RuntimeId;
        var reopened = await fixture.Handles.WithExclusiveAsync(paths, entry => entry.Open(false).RuntimeId);
        Assert.NotEqual(previous, reopened);
    }

    [Fact]
    public void LegacyMetadataTreatsMissingFieldsAsEmptyButPreservesFieldOrderAndAnalyser()
    {
        var empty = new LeanCorpusIndexMetadata();
        var missing = new LeanCorpusIndexMetadata { SearchFields = null! };
        Assert.True(LeanCorpusIndexProfileMetadataExtensions.MetadataEquals(missing, empty));
        Assert.True(LeanCorpusIndexProfileMetadataExtensions.MetadataEquals(empty, missing));
        Assert.False(LeanCorpusIndexProfileMetadataExtensions.MetadataEquals(empty, new() { DefaultAnalyser = "keyword" }));
        Assert.False(LeanCorpusIndexProfileMetadataExtensions.MetadataEquals(
            new() { SearchFields = ["Title", "Body"] }, new() { SearchFields = ["Body", "Title"] }));
        Assert.True(LeanCorpusIndexProfileMetadataExtensions.MetadataEquals(
            new() { SearchFields = ["Title", "Body"] }, new() { SearchFields = ["Title", "Body"] }));
    }

    [Fact]
    public async Task PublishedCursorRoundTripsWithTheDefaultProvider()
    {
        await using var fixture = new ProviderFixture();
        var path = fixture.Paths.Resolve(fixture.Profile.IndexFullName).StatePath;
        var token = TestContext.Current.CancellationToken;
        await LeanCorpusIndexingStateStore.PublishAsync(path, long.MaxValue, new NoOpLeanCorpusFailureInjector(), token);
        Assert.Equal(long.MaxValue, await LeanCorpusIndexingStateStore.ReadLastTaskIdAsync(path, token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedWriterIsRetiredIfTheLiveDirectoryIsReplacedOrRemoved(bool replace)
    {
        await using var fixture = new ProviderFixture();
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        // A junction lets Windows detach the live path without moving open writer files.
        var parent = Path.GetDirectoryName(paths.IndexDirectory)!;
        if (OperatingSystem.IsWindows())
        {
            var target = Directory.CreateDirectory(parent + ".original");
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false,
                WorkingDirectory = target.Parent!.FullName,
                ArgumentList = { "/d", "/c", "mklink", "/J", Path.GetFileName(parent), target.Name }
            };
            using var junction = System.Diagnostics.Process.Start(start)!;
            await junction.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, junction.ExitCode);
        }

        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var previous = await fixture.Handles.WithExclusiveAsync(paths, entry =>
        {
            Assert.Equal(paths.IndexDirectory, entry.IndexDirectory);
            return entry.Open(false).RuntimeId;
        });

        if (OperatingSystem.IsWindows())
            Directory.Delete(parent);
        else
            Directory.Move(paths.IndexDirectory, paths.IndexDirectory + ".removed");
        if (replace)
        {
            Directory.CreateDirectory(paths.IndexDirectory);
            await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Handles.WithSearcherAsync(paths, _ => true));
            Assert.Empty(Directory.EnumerateFiles(paths.IndexDirectory, "segments_*"));
        }
        else
        {
            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => fixture.Handles.WithSearcherAsync(paths, _ => true));
            Assert.False(Directory.Exists(paths.IndexDirectory));
        }
        Assert.DoesNotContain(previous, fixture.Handles.GetDiagnostics().RuntimeIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacementWaitsForTheLastOwnerToDrainBeforeOpening(bool sameRoot)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        var previous = fixture.Handles;
        var prior = Assert.Single(previous.GetDiagnostics().RuntimeIds);
        await using var next = new LeanCorpusIndexHandleCache(fixture.Paths, null,
            sameRoot ? fixture.RootHostContext : new object());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = TestContext.Current.CancellationToken;
        var limit = TimeSpan.FromSeconds(20);
        var active = previous.WithExclusiveAsync(paths, async entry =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(limit, token);
            return entry.Handle!.RuntimeId;
        });
        Task closing;
        Task<Guid> opening;
        try
        {
            await entered.Task.WaitAsync(limit, token);
            closing = previous.DisposeAsync().AsTask();
            Assert.True(previous.GetDiagnostics().AdmissionClosed);
            opening = next.WithExclusiveAsync(paths, entry => entry.Open(createIfMissing: false).RuntimeId);
            Assert.False(opening.IsCompleted);
            Assert.False(closing.IsCompleted);
            Assert.Empty(next.GetDiagnostics().RuntimeIds);
        }
        finally
        {
            release.TrySetResult();
            await active.WaitAsync(limit, token);
        }
        Assert.Equal(prior, await active);
        await closing.WaitAsync(limit, token);
        Assert.NotEqual(prior, await opening.WaitAsync(limit, token));
        Assert.True(previous.GetDiagnostics().CloseCompleted);
        Assert.Single(next.GetDiagnostics().RuntimeIds);
        next.Dispose();
        using var probe = File.Open(Path.Combine(paths.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task FailedShutdownThatReleasesItsFilesLetsANewShellOpenTheIndexes()
    {
        using var root = RepositoryTemporaryStorage.CreateDirectory("server-tests", "orchard-failed-close-");
        var resolver = new LeanCorpusIndexPathResolver(root.Path, "Default");
        var broken = resolver.Resolve("Broken");
        var healthy = resolver.Resolve("Healthy");
        var owner = new LeanCorpusIndexHandleCache(resolver);
        var failure = new IOException("Controlled Orchard flush failure");
        try
        {
            await owner.WithExclusiveAsync(healthy, entry => entry.Open(createIfMissing: true).RuntimeId);
            await owner.WithExclusiveAsync(broken, async entry =>
            {
                var handle = entry.Open(createIfMissing: true);
                await FailedWriterFlush.InjectAsync(handle.Writer, failure, TestContext.Current.CancellationToken);
                return true;
            });

            var error = await Assert.ThrowsAsync<AggregateException>(() => owner.DisposeAsync().AsTask());
            Assert.Same(failure, Assert.Single(error.InnerExceptions));
            var status = owner.GetDiagnostics();
            Assert.True(status.AdmissionClosed);
            Assert.False(status.CloseCompleted);
            Assert.Same(failure, status.CloseFailure);
            Assert.Empty(status.RuntimeIds);
            foreach (var path in new[] { healthy, broken })
            {
                using var probe = File.Open(Path.Combine(path.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }

            await using var replacement = new LeanCorpusIndexHandleCache(resolver);
            Assert.True(await replacement.WithSearcherAsync(broken, _ => true));
            Assert.True(await replacement.WithSearcherAsync(healthy, _ => true));
            Assert.Equal(2, replacement.GetDiagnostics().RuntimeIds.Count);
        }
        finally
        {
            try { await owner.DisposeAsync(); }
            catch (AggregateException error) when (error.InnerExceptions.Count == 1 && ReferenceEquals(error.InnerException, failure)) { }
        }
    }

    [Fact]
    public async Task FailedShutdownThatStillHoldsFilesRefusesANewShellWithTheTenantAndTheRemedy()
    {
        // This owner stays registered for the life of the process, so the tenant path must be used by nothing else.
        using var root = RepositoryTemporaryStorage.CreateDirectory("server-tests", "orchard-held-close-");
        var resolver = new LeanCorpusIndexPathResolver(root.Path, "Whitby");
        var held = resolver.Resolve("Held");
        var healthy = resolver.Resolve("Healthy");
        var owner = new LeanCorpusIndexHandleCache(resolver);
        await owner.WithExclusiveAsync(healthy, entry => entry.Open(createIfMissing: true).RuntimeId);
        using var stalled = await owner.WithExclusiveAsync(held, entry => StalledWriter.Hold(entry.Open(createIfMissing: true).Writer));

        var error = await Assert.ThrowsAsync<AggregateException>(() => owner.DisposeAsync().AsTask());

        Assert.IsType<TimeoutException>(Assert.Single(error.InnerExceptions));
        Assert.Single(owner.GetDiagnostics().RuntimeIds);
        await using var replacement = new LeanCorpusIndexHandleCache(resolver);
        foreach (var path in new[] { held, healthy })
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.WithSearcherAsync(path, _ => true));
            Assert.Contains("whitby", refused.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Restart", refused.Message, StringComparison.Ordinal);
            Assert.Same(error, refused.InnerException);
        }
    }

    [Fact]
    public async Task AFailedCloseDoesNotKeepTheIndexFromOpeningAgain()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        var failure = new IOException("Controlled Orchard flush failure");
        var closing = await fixture.Handles.WithExclusiveAsync(paths, async entry =>
        {
            await FailedWriterFlush.InjectAsync(entry.Handle!.Writer, failure, TestContext.Current.CancellationToken);
            return await Record.ExceptionAsync(() => entry.CloseAsync().AsTask());
        });

        Assert.Same(failure, closing);
        Assert.True(await fixture.Handles.WithSearcherAsync(paths, _ => true));
    }

    [Fact]
    public async Task AnalyserChangesReplaceTheRuntimeAndAnInvalidAnalyserLeavesNoWriter()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        var initial = Assert.Single(fixture.Handles.GetDiagnostics().RuntimeIds);
        var schema = new LeanCorpusSchemaManifest { Metadata = new LeanCorpusIndexMetadata { DefaultAnalyser = "keyword" } };
        var keyword = await fixture.Handles.WithExclusiveAsync(paths, entry => entry.Open(false, schema));
        Assert.NotEqual(initial, keyword.RuntimeId);
        Assert.Equal("keyword", keyword.DefaultAnalyserName);
        Assert.Same(keyword, await fixture.Handles.WithExclusiveAsync(paths, entry => entry.Open(false, schema)));
        var invalid = schema with { Metadata = new LeanCorpusIndexMetadata { DefaultAnalyser = "unknown" } };
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Handles.WithExclusiveAsync(paths, entry => entry.Open(false, invalid)));
        Assert.Empty(fixture.Handles.GetDiagnostics().RuntimeIds);
        using (File.Open(Path.Combine(paths.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
        var restored = await fixture.Handles.WithExclusiveAsync(paths, entry => entry.Open(false, schema));
        Assert.NotEqual(keyword.RuntimeId, restored.RuntimeId);
    }

    [Fact]
    public async Task RecoveryDiscardsAbandonedStagingAndRefusesAnUncommittedDirectory()
    {
        await using var fixture = new ProviderFixture();
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        Directory.CreateDirectory(paths.IndexDirectory);
        string pending = paths.IndexDirectory + ".rebuild";
        Directory.CreateDirectory(pending);
        await File.WriteAllTextAsync(Path.Combine(pending, "partial"), "not published", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Handles.WithSearcherAsync(paths, _ => true));
        Assert.False(Directory.Exists(pending));
        Assert.Empty(fixture.Handles.GetDiagnostics().RuntimeIds);
        Assert.Empty(Directory.EnumerateFiles(paths.IndexDirectory));
        await fixture.Handles.WithExclusiveAsync(paths, entry => entry.Open(createIfMissing: true).RuntimeId);
        Assert.True(await fixture.Handles.WithSearcherAsync(paths, _ => true));
    }

    [Fact]
    public async Task HostStopInvalidatesHistoricalOwnersAndClosesTheirSharedRuntime()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        using var lifetime = new ControlledLifetime();
        await using var replacement = new LeanCorpusIndexHandleCache(fixture.Paths, lifetime, fixture.RootHostContext);
        await replacement.WithSearcherAsync(paths, _ => true);

        var old = fixture.Handles.GetDiagnostics();
        var current = replacement.GetDiagnostics();
        Assert.NotEqual(old.CacheId, current.CacheId);
        Assert.Equal(old.RootHostId, current.RootHostId);
        Assert.Equal(old.SharedStateId, current.SharedStateId);
        Assert.Equal(2, current.ShellReferences);
        Assert.Contains(old.CacheId, current.OwnerCacheIds);
        Assert.Contains(current.CacheId, current.OwnerCacheIds);
        Assert.Equal(Assert.Single(old.RuntimeIds), Assert.Single(current.RuntimeIds));

        lifetime.StopApplication();
        lifetime.SignalStopped();
        var closed = fixture.Handles.GetDiagnostics();
        Assert.True(closed.AdmissionClosed);
        Assert.True(closed.CloseCompleted);
        Assert.Equal(0, closed.ShellReferences);
        Assert.Empty(closed.RuntimeIds);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fixture.Handles.WithSearcherAsync(paths, _ => true));
        using (File.Open(Path.Combine(paths.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Fact]
    public async Task HostStopDrainsAdmittedWorkAndRejectsAlreadyQueuedWork()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        using var lifetime = new ControlledLifetime();
        await using var replacement = new LeanCorpusIndexHandleCache(fixture.Paths, lifetime, fixture.RootHostContext);
        await replacement.WithSearcherAsync(paths, _ => true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? queued = null;
        Task<bool> admitted = fixture.Handles.WithExclusiveAsync(paths, async _ =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            return true;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            queued = replacement.WithExclusiveAsync(paths, _ => true);
            lifetime.StopApplication();
            var quiescing = replacement.GetDiagnostics();
            Assert.True(quiescing.AdmissionClosed);
            Assert.False(quiescing.CloseCompleted);
            Assert.Single(quiescing.RuntimeIds);
            Assert.Throws<IOException>(() => File.Open(Path.Combine(paths.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None).Dispose());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await queued.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            release.TrySetResult();
            await admitted;
            lifetime.SignalStopped();
            Assert.True(replacement.GetDiagnostics().CloseCompleted);
        }
        finally
        {
            release.TrySetResult();
            await admitted;
            lifetime.SignalStopped();
            if (queued is not null)
            {
                try { await queued; }
                catch (ObjectDisposedException) { }
                catch (OperationCanceledException) { }
            }
        }
    }

    [Fact]
    public async Task ClosingOneTenantLeavesTheOtherTenantsWriterAndSearcherAvailable()
    {
        string root = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("server-tests"), "leancorpus-orchard-tenants", Guid.NewGuid().ToString("N"));
        var firstPaths = new LeanCorpusIndexPathResolver(root, "First");
        var secondPaths = new LeanCorpusIndexPathResolver(root, "Second");
        await using var first = new LeanCorpusIndexHandleCache(firstPaths);
        await using var second = new LeanCorpusIndexHandleCache(secondPaths);
        var firstIndex = firstPaths.Resolve("Search");
        var secondIndex = secondPaths.Resolve("Search");
        try
        {
            await first.WithExclusiveAsync(firstIndex, entry => entry.Open(createIfMissing: true).RuntimeId);
            await second.WithExclusiveAsync(secondIndex, entry => entry.Open(createIfMissing: true).RuntimeId);
            Assert.NotEqual(first.GetDiagnostics().SharedStateId, second.GetDiagnostics().SharedStateId);
            await first.DisposeAsync();
            using (File.Open(Path.Combine(firstIndex.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
            Assert.True(await second.WithSearcherAsync(secondIndex, _ => true));
            Assert.Throws<IOException>(() => File.Open(Path.Combine(secondIndex.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None).Dispose());
            await second.DisposeAsync();
            Directory.Move(root, root + "-closed");
            Directory.Delete(root + "-closed", recursive: true);
        }
        finally
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IndependentRootHostCannotAttachToOrStopAnotherHostsRuntime()
    {
        string root = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("server-tests"), "leancorpus-orchard-roots", Guid.NewGuid().ToString("N"));
        var paths = new LeanCorpusIndexPathResolver(root, "Default");
        var index = paths.Resolve("Search");
        using var firstLifetime = new ControlledLifetime();
        using var secondLifetime = new ControlledLifetime();
        await using var first = new LeanCorpusIndexHandleCache(paths, firstLifetime);
        await using var second = new LeanCorpusIndexHandleCache(paths, secondLifetime);
        try
        {
            Guid firstRuntime = await first.WithExclusiveAsync(index, entry => entry.Open(createIfMissing: true).RuntimeId);
            InvalidOperationException collision = await Assert.ThrowsAsync<InvalidOperationException>(
                () => second.WithSearcherAsync(index, _ => true));
            Assert.Contains("another Orchard root host", collision.Message, StringComparison.Ordinal);
            Assert.NotEqual(first.GetDiagnostics().RootHostId, second.GetDiagnostics().RootHostId);
            Assert.Null(second.GetDiagnostics().SharedStateId);
            Assert.Equal(firstRuntime, Assert.Single(first.GetDiagnostics().RuntimeIds));

            secondLifetime.StopApplication();
            secondLifetime.SignalStopped();
            Assert.True(await first.WithSearcherAsync(index, _ => true));
            Assert.Equal(firstRuntime, Assert.Single(first.GetDiagnostics().RuntimeIds));
        }
        finally
        {
            firstLifetime.StopApplication();
            firstLifetime.SignalStopped();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NewRootCanOpenAfterPriorRootClosesItsPhysicalOwner()
    {
        string root = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("server-tests"), "leancorpus-orchard-root-reopen", Guid.NewGuid().ToString("N"));
        var paths = new LeanCorpusIndexPathResolver(root, "Default");
        var index = paths.Resolve("Search");
        using var firstLifetime = new ControlledLifetime();
        await using var first = new LeanCorpusIndexHandleCache(paths, firstLifetime);
        try
        {
            Guid firstRuntime = await first.WithExclusiveAsync(index, entry => entry.Open(createIfMissing: true).RuntimeId);
            firstLifetime.StopApplication();
            firstLifetime.SignalStopped();
            Assert.True(first.GetDiagnostics().CloseCompleted);
            using var nextLifetime = new ControlledLifetime();
            await using var next = new LeanCorpusIndexHandleCache(paths, nextLifetime);
            Guid nextRuntime = await next.WithSearcherAsync(index, _ => next.GetDiagnostics().RuntimeIds.Single());
            Assert.NotEqual(firstRuntime, nextRuntime);
            Assert.Throws<IOException>(() => File.Open(Path.Combine(index.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None).Dispose());
            await next.DisposeAsync();
            using (File.Open(Path.Combine(index.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
        }
        finally
        {
            firstLifetime.StopApplication();
            firstLifetime.SignalStopped();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepeatedShellHandoffsCloseEachPhysicalRuntimeExactlyOnceAtFinalOwnerRelease()
    {
        string root = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("server-tests"), "leancorpus-orchard-handoffs", Guid.NewGuid().ToString("N"));
        var paths = new LeanCorpusIndexPathResolver(root, "Default");
        var index = paths.Resolve("Search");
        var adapterSpans = new System.Collections.Concurrent.ConcurrentBag<string>();
        var closes = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var observed = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource>();
        string packageVersion = typeof(LeanCorpusIndexHandleCache).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        Assert.StartsWith("1.", packageVersion, StringComparison.Ordinal);
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Rowles.LeanCorpus" ||
                source.Name == "Rowles.LeanCorpus.OrchardCore.Search" && source.Version == packageVersion,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.Source.Name == "Rowles.LeanCorpus.OrchardCore.Search")
                    adapterSpans.Add(activity.OperationName);
                if (activity.OperationName == "leancorpus.index.runtime.close" && activity.GetTagItem("index.runtime.id") is { } id)
                {
                    closes.AddOrUpdate(id.ToString()!, 1, (_, count) => count + 1);
                    observed.GetOrAdd(id.ToString()!, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                }
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        try
        {
            for (int iteration = 0; iteration < 16; iteration++)
            {
                object rootContext = new();
                await using var original = new LeanCorpusIndexHandleCache(paths, lifetime: null, manualRootLifetimeContext: rootContext);
                await using var replacement = new LeanCorpusIndexHandleCache(paths, lifetime: null, manualRootLifetimeContext: rootContext);
                Guid runtime = await original.WithExclusiveAsync(index, entry => entry.Open(createIfMissing: true).RuntimeId);
                await replacement.WithSearcherAsync(index, _ => true);
                Assert.Equal(2, replacement.GetDiagnostics().ShellReferences);
                await original.DisposeAsync();
                Assert.Equal(runtime, Assert.Single(replacement.GetDiagnostics().RuntimeIds));
                Assert.True(await replacement.WithSearcherAsync(index, _ => true));
                await replacement.DisposeAsync();
                await replacement.DisposeAsync();
                Assert.True(replacement.GetDiagnostics().CloseCompleted);
                Assert.Equal(0, replacement.GetDiagnostics().ShellReferences);
                await observed.GetOrAdd(runtime.ToString(), _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                    .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                Assert.Equal(1, closes[runtime.ToString()]);
                using (File.Open(Path.Combine(index.IndexDirectory, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
            }
            Assert.Contains("leancorpus.orchard.shared.close", adapterSpans);
            Assert.Contains("leancorpus.orchard.ownership", adapterSpans);
            Directory.Delete(root, recursive: true);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ControlledLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;
        public void StopApplication() => _stopping.Cancel();
        internal void SignalStopped() => _stopped.Cancel();
        public void Dispose()
        {
            _started.Dispose();
            _stopping.Dispose();
            _stopped.Dispose();
        }
    }
}
