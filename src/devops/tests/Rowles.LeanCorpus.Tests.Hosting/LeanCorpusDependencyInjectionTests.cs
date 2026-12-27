using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Index.Indexer;
using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Hosting;

public sealed class LeanCorpusDependencyInjectionTests : IDisposable
{
    private readonly RepositoryTemporaryDirectory _root = RepositoryTemporaryStorage.CreateDirectory("tests", "leancorpus-di-");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _root.Dispose();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DisposalReportsEveryFailedWriterAndStillClosesHealthyIndexes(int failureCount)
    {
        var services = new ServiceCollection().AddLeanCorpus().BuildServiceProvider();
        var factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
        var failed = new List<(LeanCorpusIndexReference Index, IOException Failure)>();
        try
        {
            for (int i = 0; i < failureCount; i++)
            {
                var index = await factory.OpenAsync(Dynamic($"fault{i}", LeanCorpusIndexCreation.CreateNew), Ct);
                var failure = new IOException($"Flush failed for {index.Name}");
                using var operation = index.EnterOperation();
                await FailedWriterFlush.InjectAsync(operation.Writer, failure, Ct);
                failed.Add((index, failure));
            }

            var healthy = await factory.OpenAsync(Dynamic("healthy", LeanCorpusIndexCreation.CreateNew), Ct);
            Write(healthy, "visible");
            var error = await Record.ExceptionAsync(() => services.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct));
            if (failureCount == 1)
                Assert.Same(failed[0].Failure, error);
            else
            {
                var aggregate = Assert.IsType<AggregateException>(error);
                Assert.Equal(failureCount, aggregate.InnerExceptions.Count);
                foreach (var item in failed)
                    Assert.Contains(item.Failure, aggregate.InnerExceptions);
            }

            foreach (var (index, failure) in failed)
            {
                Assert.Equal(LeanCorpusIndexState.Faulted, index.GetDiagnostics().State);
                Assert.Same(failure, index.GetDiagnostics().LastCloseFailure);
                Assert.Throws<ObjectDisposedException>(() => index.AcquireSearcher());
                AssertWriterLockReleased(index.Path);
            }
            Assert.Equal(LeanCorpusIndexState.Closed, healthy.GetDiagnostics().State);
            AssertWriterLockReleased(healthy.Path);
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                factory.OpenAsync(Dynamic("late", LeanCorpusIndexCreation.CreateNew), Ct).AsTask());
        }
        finally
        {
            await services.DisposeAsync();
        }
    }

    [Fact]
    public async Task CloseWaitersSeeTheSameFailureAndReopenReadsOnlyCommittedData()
    {
        await using var services = new ServiceCollection().AddLeanCorpus().BuildServiceProvider();
        var factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
        var index = await factory.OpenAsync(Dynamic("failed", LeanCorpusIndexCreation.CreateNew), Ct);
        Write(index, "committed");
        var failure = new IOException("Controlled flush failure");
        Task first, second;
        Task<LeanCorpusIndexReference> reopening;
        using (var operation = index.EnterOperation())
        {
            await FailedWriterFlush.InjectAsync(operation.Writer, failure, Ct);
            first = factory.CloseAsync(index.Path, Ct).AsTask();
            await WaitForQuiescenceAsync(index);
            second = factory.CloseAsync(index.Path, Ct).AsTask();
            reopening = factory.OpenAsync(Dynamic("failed", LeanCorpusIndexCreation.OpenExisting), Ct).AsTask();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.False(reopening.IsCompleted);
        }

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(TimeSpan.FromSeconds(15), Ct)));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => second.WaitAsync(TimeSpan.FromSeconds(15), Ct)));
        var next = await reopening.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.NotEqual(index.RuntimeId, next.RuntimeId);
        Assert.Equal(1, Count(next, "committed"));
        Assert.Equal(0, Count(next, "unpublished"));
        Write(next, "recovered");
        Assert.Equal(1, Count(next, "recovered"));
    }

    [Fact]
    public async Task NamedIndexesAreIndependentAndShareOneRuntimeEach()
    {
        await using ServiceProvider services = new ServiceCollection()
            .AddLeanCorpus(indexes => indexes
                .Add("products", definition =>
                {
                    definition.Path = PathOf("products");
                    definition.Creation = LeanCorpusIndexCreation.OpenOrCreate;
                    definition.Profile = LeanCorpusConfigurationProfile.BuiltIn.With(static options => options.IndexWriter.DurableCommits = false);
                    definition.ConfigureWriter(static config => config.RamBufferSizeMB = 32);
                })
                .Add("audit", definition =>
                {
                    definition.Path = PathOf("audit");
                    definition.Creation = LeanCorpusIndexCreation.CreateNew;
                }))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        ILeanCorpusIndexProvider provider = services.GetRequiredService<ILeanCorpusIndexProvider>();
        Assert.Same(provider, services.GetRequiredService<ILeanCorpusIndexFactory>());
        Assert.Equal(["products", "audit"], provider.Names);

        LeanCorpusIndexReference[] concurrent = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => provider.AcquireAsync(i % 2 == 0 ? "products" : "audit", Ct).AsTask(), Ct)));
        LeanCorpusIndexReference products = concurrent[0];
        LeanCorpusIndexReference audit = concurrent[1];
        for (int i = 0; i < concurrent.Length; i++)
            Assert.Equal(concurrent[i % 2].RuntimeId, concurrent[i].RuntimeId);
        Assert.NotEqual(products.RuntimeId, audit.RuntimeId);

        Write(products, "kettle");
        Write(audit, "login");
        Assert.Equal(1, Count(products, "kettle"));
        Assert.Equal(0, Count(products, "login"));
        Assert.Equal(1, Count(audit, "login"));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await provider.AcquireAsync("missing", Ct));

        SearcherLease held = products.AcquireSearcher();
        ValueTask disposing = services.DisposeAsync();
        using (held)
        {
            await WaitForQuiescenceAsync(products);
            Assert.False(disposing.IsCompleted);
        }
        await disposing;

        Assert.Throws<ObjectDisposedException>(() => products.AcquireSearcher());
        Assert.Equal(LeanCorpusIndexState.Closed, products.GetDiagnostics().State);
        AssertWriterLockReleased(PathOf("products"));
    }

    [Fact]
    public void RegistrationRejectsDuplicatesAliasesAndInvalidDefinitions()
    {
        var services = new ServiceCollection();
        services.AddLeanCorpus(indexes => indexes.Add("one", definition => definition.Path = PathOf("shared")));

        Assert.Throws<ArgumentException>(() => services.AddLeanCorpus(indexes => indexes.Add("one", definition => definition.Path = PathOf("other"))));
        Assert.Throws<ArgumentException>(() => services.AddLeanCorpus(indexes => indexes.Add("two", definition => definition.Path = PathOf("shared") + Path.DirectorySeparatorChar)));
        Assert.Throws<ArgumentException>(() => services.AddLeanCorpus(indexes => indexes.Add("three", static _ => { })));
        Assert.Throws<ArgumentException>(() => services.AddLeanCorpus(indexes => indexes.Add("four", definition =>
        {
            definition.Path = PathOf("four");
            definition.Mode = LeanCorpusIndexOpenMode.ReadOnly;
            definition.Creation = LeanCorpusIndexCreation.CreateNew;
        })));

        // A second call adds to the same registry.
        services.AddLeanCorpus(indexes => indexes.Add("five", definition => definition.Path = PathOf("five")));
        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Equal(["one", "five"], provider.GetRequiredService<ILeanCorpusIndexProvider>().Names);
    }

    [Fact]
    public async Task LookupNeverCreatesAnIndexAndAFailedOpenCanBeRetried()
    {
        await using ServiceProvider services = new ServiceCollection()
            .AddLeanCorpus(indexes => indexes.Add("later", definition => definition.Path = PathOf("later")))
            .BuildServiceProvider();
        ILeanCorpusIndexProvider provider = services.GetRequiredService<ILeanCorpusIndexProvider>();

        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () => await provider.AcquireAsync("later", Ct));
        Assert.False(Directory.Exists(PathOf("later")));

        await using (LeanCorpusIndexHandle created = LeanCorpusIndexHandle.Open(PathOf("later"), new() { Creation = LeanCorpusIndexCreation.CreateNew }))
        {
        }

        // It is there now, but somebody else writes to it.
        using (var other = new IndexWriter(new MMapDirectory(PathOf("later")), new IndexWriterConfig()))
            await Assert.ThrowsAsync<WriteLockException>(async () => await provider.AcquireAsync("later", Ct));

        LeanCorpusIndexReference later = await provider.AcquireAsync("later", Ct);
        Assert.Equal(LeanCorpusIndexState.Open, later.GetDiagnostics().State);
    }

    [Fact]
    public async Task FactoryClosesAndReopensDynamicIndexesWithoutRacingTheWriterLock()
    {
        await using ServiceProvider services = new ServiceCollection()
            .AddLeanCorpus(indexes => indexes.Add("static", definition => definition.Path = PathOf("static")))
            .BuildServiceProvider();
        ILeanCorpusIndexFactory factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
        LeanCorpusIndexDefinition tenant = Dynamic("tenant", LeanCorpusIndexCreation.CreateNew);

        LeanCorpusIndexReference first = await factory.OpenAsync(tenant, Ct);
        Assert.Same(first, await factory.OpenAsync(tenant, Ct));
        Write(first, "alpha");

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await factory.OpenAsync(Dynamic("renamed", LeanCorpusIndexCreation.OpenExisting, "tenant"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await factory.OpenAsync(new LeanCorpusIndexDefinition("tenant")
        {
            Path = PathOf("tenant"),
            Mode = LeanCorpusIndexOpenMode.ReadOnly,
        }, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await factory.OpenAsync(Dynamic("other", LeanCorpusIndexCreation.OpenOrCreate, "static"), Ct));

        // Close waits for admitted work; a reopen issued meanwhile waits for the close.
        LeanCorpusIndexOperation operation = first.EnterOperation();
        Task closing = factory.CloseAsync(PathOf("tenant"), Ct).AsTask();
        Task<LeanCorpusIndexReference> reopening = factory.OpenAsync(Dynamic("tenant", LeanCorpusIndexCreation.OpenExisting), Ct).AsTask();
        using (operation)
        {
            // New work is refused from the call on, not when the close gets to run.
            Assert.Throws<ObjectDisposedException>(() => first.EnterOperation().Dispose());
            Assert.False(closing.IsCompleted);
            Assert.False(reopening.IsCompleted);
            Assert.Throws<ObjectDisposedException>(() => first.EnterOperation().Dispose());
        }
        await closing;

        LeanCorpusIndexReference second = await reopening;
        Assert.NotEqual(first.RuntimeId, second.RuntimeId);
        Assert.Equal(1, Count(second, "alpha"));

        await factory.CloseAsync(PathOf("tenant"), Ct);
        Directory.Delete(PathOf("tenant"), recursive: true);
        await factory.CloseAsync(PathOf("tenant"), Ct);
    }

    [Fact]
    public async Task ClosingWhileOpeningGivesNobodyAnOpenIndex()
    {
        await using var services = new ServiceCollection().AddLeanCorpus().BuildServiceProvider();
        var factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
        for (int i = 0; i < 20; i++)
        {
            string name = $"early{i}";
            Task<LeanCorpusIndexReference> opening = factory.OpenAsync(Dynamic(name, LeanCorpusIndexCreation.CreateNew), Ct).AsTask();
            Task closing = factory.CloseAsync(PathOf(name), Ct).AsTask();

            LeanCorpusIndexReference index = await opening;
            Assert.Throws<ObjectDisposedException>(() => index.EnterOperation().Dispose());
            await closing;
        }
    }

    [Fact]
    public async Task ALinkToAnOpenDirectoryIsTheSameIndex()
    {
        await using var services = new ServiceCollection().AddLeanCorpus().BuildServiceProvider();
        var factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
        Directory.CreateDirectory(PathOf("real"));
        LinkDirectory("link", "real");
        LinkDirectory("relative-link", "link");
        LeanCorpusIndexDefinition linked = Dynamic("shelf", LeanCorpusIndexCreation.OpenOrCreate, Path.Combine("relative-link", "shelf"));

        LeanCorpusIndexReference first = await factory.OpenAsync(Dynamic("shelf", LeanCorpusIndexCreation.CreateNew, Path.Combine("real", "shelf")), Ct);
        Assert.Same(first, await factory.OpenAsync(linked, Ct));
        await factory.CloseAsync(linked.Path!, Ct);

        Assert.Equal(LeanCorpusIndexState.Closed, first.GetDiagnostics().State);
        LeanCorpusIndexReference second = await factory.OpenAsync(linked, Ct);
        Assert.Equal(PathOf(Path.Combine("real", "shelf")), second.Path);
        var both = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => both.AddLeanCorpus(indexes => indexes
            .Add(Dynamic("one", LeanCorpusIndexCreation.OpenOrCreate, "real"))
            .Add(Dynamic("two", LeanCorpusIndexCreation.OpenOrCreate, "link"))));
    }

    [Fact]
    public async Task ALinkThatMovesWhileAnIndexOpensDoesNotMixTwoIndexes()
    {
        await using var services = new ServiceCollection().AddLeanCorpus().BuildServiceProvider();
        var factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
        foreach (string directory in new[] { "blue", "green" })
        {
            Write(await factory.OpenAsync(Dynamic("shop", LeanCorpusIndexCreation.CreateNew, directory), Ct), directory);
            await factory.CloseAsync(PathOf(directory), Ct);
        }

        LinkDirectory("current", "blue");
        LeanCorpusIndexDefinition current = Dynamic("shop", LeanCorpusIndexCreation.OpenExisting, "current");
        LeanCorpusIndexReference opened = await factory.OpenAsync(
            Dynamic("shop", LeanCorpusIndexCreation.OpenExisting, "current").ConfigureWriter(_ =>
            {
                Directory.Delete(PathOf("current"));
                LinkDirectory("current", "green");
            }), Ct);

        Assert.Equal(1, Count(opened, "blue"));
        Assert.Same(opened, await factory.OpenAsync(Dynamic("shop", LeanCorpusIndexCreation.OpenExisting, "blue"), Ct));
        Assert.Equal(1, Count(await factory.OpenAsync(current, Ct), "green"));
        await factory.CloseAsync(opened.Path, Ct);
        Assert.Equal(LeanCorpusIndexState.Closed, opened.GetDiagnostics().State);
    }

    // A symbolic link needs a privilege on Windows, and a junction does not. A junction has no relative target.
    private void LinkDirectory(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(PathOf(link), target);
            return;
        }

        string shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        using var command = System.Diagnostics.Process.Start(shell, ["/d", "/c", "mklink", "/J", PathOf(link), PathOf(target)]);
        command.WaitForExit();
        Assert.Equal(0, command.ExitCode);
    }

    [Fact]
    public async Task CancellingOneWaiterDoesNotCancelTheSharedOpenOrClose()
    {
        await using var services = new ServiceCollection().AddLeanCorpus().BuildServiceProvider();
        var factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var definition = Dynamic("shared", LeanCorpusIndexCreation.CreateNew).ConfigureWriter(_ =>
        {
            entered.SetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(20), Ct));
        });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<LeanCorpusIndexReference> cancelled = factory.OpenAsync(definition, cancellation.Token).AsTask();
        Task<LeanCorpusIndexReference> remaining;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            remaining = factory.OpenAsync(definition, Ct).AsTask();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.False(remaining.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        var index = await remaining;
        Write(index, "persisted");
        Task close;
        using (var inspector = index.OpenInspector())
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            Task cancelledClose = factory.CloseAsync(index.Path, timeout.Token).AsTask();
            close = factory.CloseAsync(index.Path, Ct).AsTask();
            await WaitForQuiescenceAsync(index);
            var reopen = factory.OpenAsync(Dynamic("shared", LeanCorpusIndexCreation.OpenExisting), timeout.Token).AsTask();
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledClose);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reopen);
            Assert.False(close.IsCompleted);
            Assert.Single(inspector.GetPostings("body", "persisted"));
        }
        await close.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        AssertWriterLockReleased(index.Path);
    }

    [Fact]
    public async Task CloseDuringFailedOpenReleasesTheRegistrationForRetry()
    {
        await using var services = new ServiceCollection().AddLeanCorpus().BuildServiceProvider();
        var factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var definition = Dynamic("retry", LeanCorpusIndexCreation.CreateNew).ConfigureWriter(_ =>
        {
            entered.SetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(20), Ct));
            throw new InvalidOperationException("Failed writer configuration");
        });
        var opening = factory.OpenAsync(definition, Ct).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var closing = factory.CloseAsync(PathOf("retry"), Ct).AsTask();
        release.Set();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => opening);
        Assert.Equal("Failed writer configuration", failure.Message);
        await closing.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var retry = await factory.OpenAsync(Dynamic("retry", LeanCorpusIndexCreation.CreateNew), Ct);
        Assert.Equal(LeanCorpusIndexState.Open, retry.GetDiagnostics().State);
    }

    [Fact]
    public async Task ReferenceCommitsRefreshesAndReopensReadOnly()
    {
        using (var services = new ServiceCollection().AddLeanCorpus().BuildServiceProvider())
        {
            var factory = services.GetRequiredService<ILeanCorpusIndexFactory>();
            var index = await factory.OpenAsync(Dynamic("catalogue", LeanCorpusIndexCreation.CreateNew), Ct);
            using (var operation = index.EnterOperation(allowFaultedWriter: false))
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", "green"));
                operation.Writer.AddDocument(document);
            }
            index.Commit();
            index.Refresh();
            Assert.Equal(1, Count(index, "green"));
            await factory.CloseAsync(index.Path, Ct);

            var definition = Dynamic("catalogue", LeanCorpusIndexCreation.OpenExisting);
            definition.Mode = LeanCorpusIndexOpenMode.ReadOnly;
            definition.ConfigureWriter(_ => Assert.Fail("A read-only open configured a writer."));
            definition.ConfigureSearchers(config => config.RefreshInterval = TimeSpan.FromSeconds(12));
            definition.ConfigureSearchers(config => Assert.Equal(TimeSpan.FromSeconds(12), config.RefreshInterval));
            var reader = await factory.OpenAsync(definition, Ct);
            Assert.Equal(LeanCorpusIndexOpenMode.ReadOnly, reader.Mode);
            Assert.Equal(PathOf("catalogue"), reader.Path);
            Assert.Equal(1, Count(reader, "green"));
            Assert.Throws<InvalidOperationException>(() => reader.Commit());
            using var read = reader.EnterOperation();
            Assert.Throws<InvalidOperationException>(() => read.Writer);
        }
        Directory.Delete(PathOf("catalogue"), recursive: true);
    }

    [Fact]
    public void RegistrationsAccumulateAndRejectUndefinedModes()
    {
        var services = new ServiceCollection().AddLeanCorpus(indexes => indexes.Add(Dynamic("first", LeanCorpusIndexCreation.OpenExisting)));
        services.AddLeanCorpus(indexes =>
        {
            Assert.Equal(["first"], indexes.Names);
            var invalid = Dynamic("bad", LeanCorpusIndexCreation.OpenExisting);
            invalid.Mode = (LeanCorpusIndexOpenMode)99;
            Assert.Throws<ArgumentException>(() => indexes.Add(invalid));
            Assert.Throws<ArgumentException>(() => indexes.Add(Dynamic("bad", (LeanCorpusIndexCreation)99)));
            indexes.Add(Dynamic("second", LeanCorpusIndexCreation.OpenExisting));
        });
        using var provider = services.BuildServiceProvider();
        Assert.Equal(["first", "second"], provider.GetRequiredService<ILeanCorpusIndexProvider>().Names);
    }

    private static async Task WaitForQuiescenceAsync(LeanCorpusIndexReference index)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (index.GetDiagnostics().State == LeanCorpusIndexState.Open)
            await Task.Delay(5, timeout.Token);
        Assert.Equal(LeanCorpusIndexState.Quiescing, index.GetDiagnostics().State);
    }

    private LeanCorpusIndexDefinition Dynamic(string name, LeanCorpusIndexCreation creation, string? directory = null) => new(name)
    {
        Path = PathOf(directory ?? name),
        Creation = creation,
        Profile = LeanCorpusConfigurationProfile.BuiltIn.With(static options =>
        {
            options.IndexWriter.DurableCommits = false;
            options.SearcherManager.RefreshInterval = TimeSpan.FromHours(1);
        }),
    };

    private string PathOf(string name) => Path.Combine(_root.Path, name);

    private static void Write(LeanCorpusIndexReference index, string value)
    {
        using LeanCorpusIndexOperation operation = index.EnterOperation();
        var document = new LeanDocument();
        document.Add(new TextField("body", value));
        operation.Writer.AddDocument(document);
        operation.Commit(refresh: true);
    }

    private static int Count(LeanCorpusIndexReference index, string value)
    {
        using SearcherLease lease = index.AcquireSearcher();
        return lease.Searcher.Search(new TermQuery("body", value), 10, Ct).TotalHits;
    }

    private static void AssertWriterLockReleased(string path)
    {
        using FileStream _ = File.Open(Path.Combine(path, "write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
}
