using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Unit tests for <see cref="SearcherLease"/> and <see cref="RefreshFailedEventArgs"/>.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SearcherLeaseTests : IClassFixture<TestDirectoryFixture>
{
    private readonly string _root;

    public SearcherLeaseTests(TestDirectoryFixture fixture) => _root = fixture.Path;

    private string SubDir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static MMapDirectory BuildIndex(string dir, params string[] bodies)
    {
        var mmap = new MMapDirectory(dir);
        using var writer = new IndexWriter(mmap, new IndexWriterConfig());
        foreach (var body in bodies)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", body));
            writer.AddDocument(doc);
        }
        writer.Commit();
        return mmap;
    }

    // ── SearcherLease ────────────────────────────────────────────────────────

    /// <summary>
    /// Verifies the Acquire Lease: Returns Searcher scenario.
    /// </summary>
    [Fact(DisplayName = "Acquire Lease: Returns Searcher")]
    public void AcquireLease_ReturnsSearcher()
    {
        var dir = BuildIndex(SubDir(nameof(AcquireLease_ReturnsSearcher)), "hello world");
        using var mgr = new SearcherManager(dir);

        using var lease = mgr.AcquireLease();
        Assert.NotNull(lease.Searcher);
    }

    /// <summary>
    /// Verifies the Acquire Lease: Searcher Is Usable For Search scenario.
    /// </summary>
    [Fact(DisplayName = "Acquire Lease: Searcher Is Usable For Search")]
    public void AcquireLease_SearcherIsUsableForSearch()
    {
        var dir = BuildIndex(SubDir(nameof(AcquireLease_SearcherIsUsableForSearch)), "hello world");
        using var mgr = new SearcherManager(dir);

        using var lease = mgr.AcquireLease();
        var results = lease.Searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
    }

    [Fact(DisplayName = "Acquire Lease: Dispose Releases Reference")]
    public void AcquireLease_Dispose_ReleasesReference()
    {
        using var dir = BuildIndex(SubDir(nameof(AcquireLease_Dispose_ReleasesReference)), "test");
        using var mgr = new SearcherManager(dir);
        var query = new TermQuery("body", "test");
        var lease = mgr.AcquireLease();

        AddDocument(dir, "test again");
        Assert.True(mgr.MaybeRefresh());

        // The manager has moved on, so only the lease keeps the old searcher open.
        Assert.Equal(1, lease.Searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => lease.Searcher.Search(query, 10, TestContext.Current.CancellationToken));
        using var current = mgr.AcquireLease();
        Assert.Equal(2, current.Searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the Acquire Lease: Dispose Is Idempotent scenario.
    /// </summary>
    [Fact(DisplayName = "Acquire Lease: Dispose Is Idempotent")]
    public void AcquireLease_Dispose_IsIdempotent()
    {
        using var dir = BuildIndex(SubDir(nameof(AcquireLease_Dispose_IsIdempotent)), "test");
        using var mgr = new SearcherManager(dir);
        var query = new TermQuery("body", "test");
        var lease = mgr.AcquireLease();
        var other = mgr.AcquireLease();

        lease.Dispose();
        lease.Dispose();
        lease.Dispose();

        // Only its own reference was given back: the manager and the other lease still hold the searcher.
        Assert.Equal(1, mgr.AcquireLease().Searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
        AddDocument(dir, "test again");
        Assert.True(mgr.MaybeRefresh());
        Assert.Equal(1, other.Searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the Acquire Lease: Multiple Concurrent Leases Are Supported scenario.
    /// </summary>
    [Fact(DisplayName = "Acquire Lease: Multiple Concurrent Leases Are Supported")]
    public void AcquireLease_MultipleConcurrentLeases_AreSupported()
    {
        using var dir = BuildIndex(SubDir(nameof(AcquireLease_MultipleConcurrentLeases_AreSupported)), "test");
        using var mgr = new SearcherManager(dir);
        var query = new TermQuery("body", "test");
        var leases = new[] { mgr.AcquireLease(), mgr.AcquireLease(), mgr.AcquireLease() };
        var searcher = leases[0].Searcher;
        Assert.All(leases, lease => Assert.Same(searcher, lease.Searcher));

        AddDocument(dir, "test again");
        Assert.True(mgr.MaybeRefresh());

        // The searcher that was replaced lives until the last of the three is given back.
        foreach (var lease in leases)
        {
            Assert.Equal(1, searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
            lease.Dispose();
        }
        Assert.Throws<ObjectDisposedException>(() => searcher.Search(query, 10, TestContext.Current.CancellationToken));
    }

    // ── RefreshFailedEventArgs ────────────────────────────────────────────────

    /// <summary>
    /// Verifies the Refresh Failed Event Args: Constructor Sets Error scenario.
    /// </summary>
    [Fact(DisplayName = "Refresh Failed Event Args: Constructor Sets Error")]
    public void RefreshFailedEventArgs_Constructor_SetsError()
    {
        var err = new InvalidOperationException("boom");
        var args = new RefreshFailedEventArgs(err, 1);

        Assert.Same(err, args.Error);
    }

    /// <summary>
    /// Verifies the Refresh Failed Event Args: Constructor Sets Consecutive Failures scenario.
    /// </summary>
    [Fact(DisplayName = "Refresh Failed Event Args: Constructor Sets Consecutive Failures")]
    public void RefreshFailedEventArgs_Constructor_SetsConsecutiveFailures()
    {
        var args = new RefreshFailedEventArgs(new Exception("x"), 7);
        Assert.Equal(7L, args.ConsecutiveFailures);
    }

    /// <summary>
    /// Verifies the Refresh Failed Event Args: At Is Near Current Utc scenario.
    /// </summary>
    [Fact(DisplayName = "Refresh Failed Event Args: At Is Near Current Utc")]
    public void RefreshFailedEventArgs_At_IsNearCurrentUtc()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);
        var args = new RefreshFailedEventArgs(new Exception("x"), 1);
        var after = DateTime.UtcNow.AddSeconds(1);

        Assert.InRange(args.At, before, after);
    }

    /// <summary>
    /// Verifies the Refresh Failed Event Args: Is Event Args scenario.
    /// </summary>
    [Fact(DisplayName = "Refresh Failed Event Args: Is Event Args")]
    public void RefreshFailedEventArgs_IsEventArgs()
    {
        var args = new RefreshFailedEventArgs(new Exception(), 0);
        Assert.IsAssignableFrom<EventArgs>(args);
    }

    private static void AddDocument(MMapDirectory directory, string text)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        var document = new LeanDocument();
        document.Add(new TextField("body", text));
        writer.AddDocument(document);
        writer.Commit();
    }
}
