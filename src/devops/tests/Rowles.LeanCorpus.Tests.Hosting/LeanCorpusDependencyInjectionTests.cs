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

        LeanCorpusIndexReference[] concurrent = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => provider.AcquireAsync("products", Ct).AsTask()));
        Assert.Single(concurrent.Select(static reference => reference.RuntimeId).Distinct());
        LeanCorpusIndexReference products = concurrent[0];
        LeanCorpusIndexReference audit = await provider.AcquireAsync("audit", Ct);
        Assert.NotEqual(products.RuntimeId, audit.RuntimeId);

        Write(products, "kettle");
        Write(audit, "login");
        Assert.Equal(1, Count(products, "kettle"));
        Assert.Equal(0, Count(products, "login"));
        Assert.Equal(1, Count(audit, "login"));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await provider.AcquireAsync("missing", Ct));

        SearcherLease held = products.AcquireSearcher();
        ValueTask disposing = services.DisposeAsync();
        await Task.Delay(50, Ct);
        Assert.False(disposing.IsCompleted);
        held.Dispose();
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
        await Task.Delay(50, Ct);
        Assert.False(closing.IsCompleted);
        Assert.False(reopening.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => first.EnterOperation());
        operation.Dispose();
        await closing;

        LeanCorpusIndexReference second = await reopening;
        Assert.NotEqual(first.RuntimeId, second.RuntimeId);
        Assert.Equal(1, Count(second, "alpha"));

        await factory.CloseAsync(PathOf("tenant"), Ct);
        Directory.Delete(PathOf("tenant"), recursive: true);
        await factory.CloseAsync(PathOf("tenant"), Ct);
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
