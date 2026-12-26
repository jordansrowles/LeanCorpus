using Rowles.LeanCorpus.Tests.Core.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Additional unit tests for <see cref="QueryCache"/> covering the Clear method
/// and fingerprint paths not exercised by the main cache integration tests.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class QueryCacheClearTests
{
    #region Clear

    [Fact(DisplayName = "Clear: Removes All Entries")]
    public void Clear_RemovesAllEntries()
    {
        var cache = new QueryCache(50);
        cache.Put(new TermQuery("f", "a"), 10, TopDocs.Empty);
        cache.Put(new TermQuery("f", "b"), 10, TopDocs.Empty);
        Assert.Equal(2, cache.Count);

        cache.Clear();

        Assert.Equal(0, cache.Count);
        Assert.Null(cache.TryGet(new TermQuery("f", "a"), 10));
        Assert.Null(cache.TryGet(new TermQuery("f", "b"), 10));
    }

    [Fact(DisplayName = "Clear: Resets Hit Counter")]
    public void Clear_ResetsHitCounter()
    {
        var cache = new QueryCache(50);
        var q = new TermQuery("f", "a");
        cache.Put(q, 10, TopDocs.Empty);
        cache.TryGet(q, 10); // hit

        cache.Clear();

        Assert.Equal(0, cache.Hits);
    }

    [Fact(DisplayName = "Clear: Resets Miss Counter")]
    public void Clear_ResetsMissCounter()
    {
        var cache = new QueryCache(50);
        cache.TryGet(new TermQuery("f", "z"), 10);
        Assert.Equal(1, cache.Misses);

        cache.Clear();

        Assert.Equal(0, cache.Misses);
    }

    [Fact(DisplayName = "Clear: Invalidates Previous Entries")]
    public void Clear_InvalidatesPreviousEntries()
    {
        var cache = new QueryCache(50);
        var q = new TermQuery("f", "a");
        cache.Put(q, 10, TopDocs.Empty);
        cache.Clear();

        var result = cache.TryGet(q, 10);
        Assert.Null(result);
    }

    [Fact(DisplayName = "Clear: New Entries Can Be Added After Clear")]
    public void Clear_NewEntriesCanBeAddedAfterClear()
    {
        var cache = new QueryCache(50);
        cache.Put(new TermQuery("f", "old"), 10, TopDocs.Empty);
        cache.Clear();

        var q = new TermQuery("f", "new");
        cache.Put(q, 10, TopDocs.Empty);

        Assert.NotNull(cache.TryGet(q, 10));
    }

    #endregion

    #region QueryCache constructor validation

    [Fact(DisplayName = "Constructor: Throws When Max Entries Less Than One")]
    public void Constructor_ThrowsWhenMaxEntriesLessThanOne()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueryCache(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueryCache(-1));
    }

    #endregion

    #region QueryFingerprint paths (via Put/TryGet)

    [Fact(DisplayName = "Cache: DisjunctionMaxQuery Is Fingerprinted Correctly")]
    public void Cache_DisjunctionMaxQuery_IsFingerprintedCorrectly()
    {
        static DisjunctionMaxQuery Make(float tie, string first, string second) => new DisjunctionMaxQuery(tie)
            .Add(new TermQuery("title", first))
            .Add(new TermQuery("body", second));

        QueryIdentity.AssertCached(
            static () => Make(0.2f, "foo", "foo"),
            Make(0.3f, "foo", "foo"),
            Make(0.2f, "bar", "foo"),
            Make(0.2f, "foo", "bar"),
            new DisjunctionMaxQuery(0.2f).Add(new TermQuery("title", "foo")));
    }

    [Fact(DisplayName = "Cache: ConstantScoreQuery Is Fingerprinted Correctly")]
    public void Cache_ConstantScoreQuery_IsFingerprintedCorrectly()
    {
        QueryIdentity.AssertCached(
            static () => new ConstantScoreQuery(new TermQuery("f", "t"), 3.0f),
            new ConstantScoreQuery(new TermQuery("f", "t"), 4.0f),
            new ConstantScoreQuery(new TermQuery("f", "u"), 3.0f),
            new TermQuery("f", "t"));
    }

    [Fact(DisplayName = "Cache: RangeQuery Is Fingerprinted Correctly")]
    public void Cache_RangeQuery_IsFingerprintedCorrectly()
    {
        QueryIdentity.AssertCached(
            static () => new RangeQuery("price", 10.0, 50.0),
            new RangeQuery("cost", 10.0, 50.0),
            new RangeQuery("price", 11.0, 50.0),
            new RangeQuery("price", 10.0, 51.0),
            new RangeQuery("price", 10.0, 50.0, includeMin: false),
            new RangeQuery("price", 10.0, 50.0, includeMax: false));
    }

    [Fact(DisplayName = "Cache: FuzzyQuery Is Fingerprinted Correctly")]
    public void Cache_FuzzyQuery_IsFingerprintedCorrectly()
    {
        QueryIdentity.AssertCached(
            static () => new FuzzyQuery("body", "hello", maxEdits: 1, maxExpansions: 20),
            new FuzzyQuery("title", "hello", maxEdits: 1, maxExpansions: 20),
            new FuzzyQuery("body", "hullo", maxEdits: 1, maxExpansions: 20),
            new FuzzyQuery("body", "hello", maxEdits: 2, maxExpansions: 20),
            new FuzzyQuery("body", "hello", maxEdits: 1, maxExpansions: 21));
    }

    [Fact(DisplayName = "Cache: BlockJoinQuery Is Fingerprinted Correctly")]
    public void Cache_BlockJoinQuery_IsFingerprintedCorrectly()
    {
        QueryIdentity.AssertCached(
            static () => new BlockJoinQuery(new TermQuery("category", "shoes")),
            new BlockJoinQuery(new TermQuery("category", "boots")),
            new TermQuery("category", "shoes"));
    }

    [Fact(DisplayName = "Cache: PrefixQuery Is Fingerprinted Correctly")]
    public void Cache_PrefixQuery_IsFingerprintedCorrectly()
    {
        QueryIdentity.AssertCached(
            static () => new PrefixQuery("body", "hel", 20),
            new PrefixQuery("title", "hel", 20),
            new PrefixQuery("body", "he", 20),
            new PrefixQuery("body", "hel", 21),
            new PrefixQuery("body", "hel"));
    }

    [Fact(DisplayName = "Cache: WildcardQuery Is Fingerprinted Correctly")]
    public void Cache_WildcardQuery_IsFingerprintedCorrectly()
    {
        QueryIdentity.AssertCached(
            static () => new WildcardQuery("body", "hel*", 20),
            new WildcardQuery("title", "hel*", 20),
            new WildcardQuery("body", "he*", 20),
            new WildcardQuery("body", "hel*", 21),
            new WildcardQuery("body", "hel*"));
    }

    #endregion
}
